using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Dalamud.Utility.Signatures;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Sound;
using MareSynchronos.MareConfiguration;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;
using System.Text;

namespace MareSynchronos.Interop.Ipc;

// Experimental music. The game owns the timeline cue. Only effects created here are removed here

// This system works by adding a new avfx with the new scd to the actor and stopping playback on the old one once the new one starts
// The original avfx still owns the visuals/vfx while the new ones that get created own the new songs
// There are a lot of checks for what is playing and who is playing it, but there is no guarantee this is perfect nor works 100% yet

public sealed partial class ExperimentalMusic : BackgroundService, IMediatorSubscriber
{
    public const string Cue = "vfx/bpmloop-others.avfx";
    public const string Song = "sound/bpmloop.scd";

    private unsafe delegate nint CreateEffect(byte* path, nint caster, nint target, float duration, byte flags, ushort bind, byte mode);
    private delegate nint RemoveEffect(nint effect, byte mode);

    private readonly ILogger _logger;
    private readonly IFramework _framework;
    private readonly IObjectTable _objects;
    private readonly IGameInteropProvider _interop;
    private readonly ISigScanner _scanner;
    private int _disposed;
    private readonly TaskCompletionSource _enableRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _hooksReady;

    [Signature("40 53 55 56 57 48 81 EC ?? ?? ?? ?? 0F 29 B4 24 ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ?? 0F B6 AC 24 ?? ?? ?? ?? 0F 28 F3 49 8B F8", DetourName = nameof(OnCreate))]
    private readonly Hook<CreateEffect>? _createHook;

    [Signature("40 53 55 56 57 48 81 EC ?? ?? ?? ?? 0F 29 B4 24 ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ?? 0F B6 AC 24 ?? ?? ?? ?? 0F 28 F3 49 8B F8")]
    private readonly CreateEffect? _create;

    private Hook<RemoveEffect>? _removeHook;
    private RemoveEffect? _remove;
    private nint _lastCueActor;
    private ushort _cueIndex;
    private ulong _cueId;
    private ushort _cueTimeline;
    private nint _retiringEffect;
    private nint _ownedEffect;
    private bool _spawning;
    private Playback? _playback;
    private Playback? _retiringPlayback;
    private nint _naturalEffect;
    private long _naturalStart;

    private sealed record Playback(ushort Index, ulong Id, nint Actor, ushort Timeline, string? Previous, string Target, Guid Collection)
    {
        public readonly TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly long Start = Environment.TickCount64;
        public long LastPoll;
    }

    public ExperimentalMusic(ILogger<ExperimentalMusic> logger, IFramework framework, IObjectTable objects, IGameInteropProvider interop, ISigScanner scanner,
        IpcCallerPenumbra penumbra, DalamudUtilService dalamudUtil, MareConfigService configService, MareMediator mediator)
    {
        _logger = logger;
        _framework = framework;
        _objects = objects;
        _interop = interop;
        _scanner = scanner;
        _penumbra = penumbra;
        _dalamudUtil = dalamudUtil;
        _configService = configService;
        Mediator = mediator;
        _selectionToken = _selectionCancellation.Token;
        _redrawEnabled = configService.Current.UseExperimentalRedrawHandler;

        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => UpdateSettings());
        Mediator.Subscribe<ZoneSwitchStartMessage>(this, _ => ResetMusic());
        Mediator.Subscribe<DalamudLogoutMessage>(this, _ => ResetMusic());
        Mediator.Subscribe<PenumbraRedrawMessage>(this, msg =>
        {
            if (_active && _framework.IsInFrameworkUpdateThread)
            {
                ActorRedrawnOnFramework(msg.Address);
            }
        });
    }

    public MareMediator Mediator { get; }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _active = false;
        Mediator.UnsubscribeAll(this);
        _penumbra.ResourcePathResolved -= OnResourcePathResolved;
        _penumbra.ModSettingUpdated -= OnModSettingChanged;
        _penumbra.CollectionPathsChanging -= OnCollectionPathsChanging;
        _selectionCancellation.Cancel();
        _selectionCancellation.Dispose();

        base.Dispose();

        _hooksReady = false;
        _framework.Update -= Update;

        if (_playback != null)
        {
            _framework.RunOnFrameworkThread(() => EndPlayback("plugin unloading")).GetAwaiter().GetResult();
        }

        if (_createHook is { IsDisposed: false })
        {
            _createHook.Dispose();
        }

        if (_removeHook is { IsDisposed: false })
        {
            _removeHook.Dispose();
        }
    }

    // one-time setup for the experimental music hooks
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _enableRequested.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
        try
        {
            _interop.InitializeFromAttributes(this);
            // skip the first instruction, find where FFXIV stores the address of its remove-effect function, then read that address
            var removeSlot = _scanner.GetStaticAddressFromSig("0F 11 48 10 48 8D 05", 4);
            var remove = Marshal.ReadIntPtr(removeSlot);
            if (_createHook == null || _create == null || remove == 0)
            {
                throw new InvalidOperationException("Could not resolve the actor effect entry points");
            }

            _remove = Marshal.GetDelegateForFunctionPointer<RemoveEffect>(remove);
            _removeHook = _interop.HookFromAddress<RemoveEffect>(remove, OnRemove);
            _hooksReady = true;
        }
        catch (Exception ex)
        {
            _createHook?.Dispose();
            _removeHook?.Dispose();
            _logger.LogWarning(ex, "[MUSIC] Actor effect hooks unavailable");
        }
    }

    private bool TryEnable()
    {
        _enableRequested.TrySetResult();
        if (!_hooksReady)
        {
            return false;
        }

        if (_createHook!.IsEnabled)
        {
            return true;
        }

        try
        {
            _removeHook!.Enable();
            _createHook.Enable();
            _framework.Update += Update;
            _logger.LogTrace("[MUSIC] Experimental music pilot ready");

            return true;
        }
        catch (Exception ex)
        {
            _hooksReady = false;
            _createHook?.Disable();
            _removeHook?.Disable();
            _logger.LogTrace(ex, "[MUSIC] Actor effect hooks unavailable");

            return false;
        }
    }

    private void Disable()
    {
        _framework.Update -= Update;
        ResetOnFramework("experimental audio disabled");
        _createHook?.Disable();
        _removeHook?.Disable();
        Interlocked.Exchange(ref _naturalEffect, 0);
    }

    private bool Observed(nint actor)
    {
        return _framework.IsInFrameworkUpdateThread && actor != 0 && _lastCueActor == actor
            && _objects[_cueIndex] is { } player && player.Address == actor && player.GameObjectId == _cueId && GetTimeline(actor) == _cueTimeline;
    }

    private unsafe void ObserveSongOnFramework(IPlayerCharacter player, string file)
    {
        if (_createHook is not { IsEnabled: true } || !_framework.IsInFrameworkUpdateThread || Observed(player.Address))
        {
            return;
        }

        RememberDancer(player, "Penumbra SCD");
        if (!_logger.IsEnabled(LogLevel.Trace) || !Path.IsPathFullyQualified(file)) // Avoid scheduling a framework tick to scan playing voices
        {
            return;
        }

        var actor = player.Address;
        _ = _framework.RunOnTick(() =>
        {
            if (_createHook is { IsDisposed: false, IsEnabled: true } && Observed(actor))
            {
                var (voice, _) = FindPlaying(file);
                _logger.LogTrace("[MUSIC] DJ voice sample actor: {actor:X} playingMatches: {matches} file: {file}", actor, voice.Count, file);
            }
        }, TimeSpan.FromMilliseconds(500));
    }

    private unsafe Task<bool> ReplaceOnFramework(ushort index, nint actor, string? previous, string target, Guid collection = default)
    {
        if (!_framework.IsInFrameworkUpdateThread || _createHook is not { IsEnabled: true } || _objects[index] is not IPlayerCharacter player || player.Address != actor
            || (previous != null && !Path.IsPathFullyQualified(previous)) || !Path.IsPathFullyQualified(target)
            || (_playback != null && _playback.Actor != actor) || (collection == Guid.Empty && !Observed(actor)))
        {
            _logger.LogTrace("[MUSIC] Swap ineligible actor: {actor:X} observedActor: {observed:X} index: {index}", actor, _lastCueActor, index);

            return Task.FromResult(false);
        }

        if (_playback is { } current && current.Actor == actor && SameFile(current.Target, target))
        {
            return current.Started.Task;
        }

        if (_playback is { } pending && !pending.Started.Task.IsCompleted)
        {
            previous = pending.Previous;
            CancelReplacement(pending, "superseded by a new selection");
            if (previous != null && SameFile(previous, target))
            {
                return Task.FromResult(FindPlaying(target).First.Unique != null);
            }
        }

        // Match the actual SCD resource, not just the last resource-load notification
        var (previousMatch, targetMatch) = FindPlaying(previous, target);
        int previousVoices = previousMatch.Count, targetVoices = targetMatch.Count;
        bool observed = Observed(actor);
        if (previousVoices == 0 && targetVoices == 1 && observed)
        {
            return Task.FromResult(true);
        }

        if (collection != Guid.Empty && previous != null && !observed && previousVoices == 0 && targetVoices == 0)
        {
            _logger.LogTrace("[MUSIC] Prepared new selection for the next DJ cue actor: {actor:X}", actor);

            return Task.FromResult(true);
        }

        // A late first mapping can restart the cue only if this actor requested it on the current timeline
        if (targetVoices != 0 || (previous == null ? !observed : previousVoices != 1))
        {
            _logger.LogTrace("[MUSIC] Swap declined actor: {actor:X} previousVoices: {previousVoices} targetVoices: {targetVoices} previous: {file}", actor, previousVoices, targetVoices, previous);

            return Task.FromResult(false);
        }

        // A receiver can join mid-dance. Its pair collection and a unique playing old track identify this single-DJ swap
        if (!observed)
        {
            RememberDancer(player, "pair collection and playing song");
        }

        var playback = new Playback(index, _cueId, actor, _cueTimeline, previous, target, collection);
        _spawning = true;
        try
        {
            fixed (byte* cue = "vfx/bpmloop-others.avfx\0"u8)
            {
                var next = _create!(cue, actor, actor, -1, 0, 0, 0);
                if (next == 0)
                {
                    return Task.FromResult(false);
                }

                _retiringEffect = Interlocked.Exchange(ref _ownedEffect, next);
            }
        }
        finally
        {
            _spawning = false;
        }

        _retiringPlayback = _playback;
        _playback = playback;
        _logger.LogTrace("[MUSIC] Started replacement effect actor: {actor:X} timeline: {timeline} previous: {previous} target: {target}", actor, playback.Timeline, previous, target);

        return playback.Started.Task;
    }

    private static bool SameFile(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }

        // Compare one component at a time so either Windows separator works without allocating new paths
        while (true)
        {
            int separator = a.IndexOfAny('/', '\\');
            if (separator < 0)
            {
                return a.Equals(b, StringComparison.OrdinalIgnoreCase);
            }

            if (b[separator] is not ('/' or '\\') || !a[..separator].Equals(b[..separator], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            a = a[(separator + 1)..];
            b = b[(separator + 1)..];
        }
    }

    private unsafe void StopOnFramework(nint actor, string file)
    {
        if (!Observed(actor))
        {
            return;
        }

        EndPlayback("song disabled");
        var voice = FindPlaying(file).First.Unique;
        if (voice != null)
        {
            voice->Stop(0);
        }
    }

    private void ActorRedrawnOnFramework(nint actor)
    {
        if (_playback?.Actor == actor)
        {
            EndPlayback("actor redrawn");
        }
    }

    private void CollectionRemovedOnFramework(Guid collection)
    {
        if (collection != Guid.Empty && _playback?.Collection == collection)
        {
            EndPlayback("pair music mapping removed");
        }
    }

    private void ResetOnFramework(string reason)
    {
        _lastCueActor = 0;
        EndPlayback(reason);
    }

    private void RememberDancer(IPlayerCharacter player, string source)
    {
        _lastCueActor = player.Address;
        _cueIndex = player.ObjectIndex;
        _cueId = player.GameObjectId;
        _cueTimeline = GetTimeline(player.Address);
        _logger.LogTrace("[MUSIC] Dancer identified source: {source} actor: {actor:X} index: {index} timeline: {timeline}", source, _lastCueActor, _cueIndex, _cueTimeline);
    }

    private unsafe nint OnCreate(byte* path, nint caster, nint target, float duration, byte flags, ushort bind, byte mode)
    {
        // Other effects take the original path with no string allocation
        bool cue = path != null && MemoryMarshal.CreateReadOnlySpanFromNullTerminated(path).SequenceEqual("vfx/bpmloop-others.avfx"u8);
        bool observed = false;
        if (cue && !_spawning && caster != 0 && _framework.IsInFrameworkUpdateThread && _objects.CreateObjectReference(caster) is IPlayerCharacter player)
        {
            if (_playback?.Actor == caster)
            {
                EndPlayback("timeline started a new cue");
            }

            observed = true;
            RememberDancer(player, "timeline cue");
        }

        var effect = _createHook!.Original(path, caster, target, duration, flags, bind, mode);
        if (observed)
        {
            _naturalStart = Environment.TickCount64;
            Volatile.Write(ref _naturalEffect, effect);
        }

        return effect;
    }

    private nint OnRemove(nint effect, byte mode)
    {
        // A game-side removal invalidates our reference before the engine can reuse the address
        if (effect != 0 && effect == Volatile.Read(ref _ownedEffect))
        {
            Interlocked.CompareExchange(ref _ownedEffect, 0, effect);
        }

        if (effect != 0 && effect == Volatile.Read(ref _retiringEffect))
        {
            Interlocked.CompareExchange(ref _retiringEffect, 0, effect);
        }

        if (effect != 0 && effect == Volatile.Read(ref _naturalEffect) && Interlocked.CompareExchange(ref _naturalEffect, 0, effect) == effect)
        {
            _logger.LogTrace("[MUSIC] Original timeline effect released after {elapsed} ms", Environment.TickCount64 - Volatile.Read(ref _naturalStart));
        }

        return _removeHook!.Original(effect, mode);
    }

    private unsafe static ushort GetTimeline(nint actor)
    {
        return ((Character*)actor)->Timeline.TimelineSequencer.TimelineIds[0];
    }

    private unsafe void Update(IFramework framework)
    {
        if (_playback is not { } playback)
        {
            return;
        }

        var actor = _objects[playback.Index];
        if (actor == null || actor.Address != playback.Actor || actor.GameObjectId != playback.Id || GetTimeline(actor.Address) != playback.Timeline)
        {
            EndPlayback("actor or animation changed");

            return;
        }

        var now = Environment.TickCount64;
        if (playback.Started.Task.IsCompleted || now - playback.LastPoll < 50)
        {
            return;
        }

        playback.LastPoll = now;
        var (target, previous) = FindPlaying(playback.Target, playback.Previous);
        if (target.Unique != null)
        {
            var old = previous.Unique;
            if (old != null)
            {
                old->Stop(0);
            }

            if (_logger.IsEnabled(LogLevel.Trace)) // Avoid querying the native sound for its playback time
            {
                _logger.LogTrace("[MUSIC] Confirmed new song actor: {actor:X} timeline: {timeline} elapsed: {elapsed} previousPlaying: {old}",
                    actor.Address, playback.Timeline, target.Unique->GetElapsedTime(), old != null);
            }

            RemoveEffectHandle(ref _retiringEffect);
            _retiringPlayback = null;
            playback.Started.TrySetResult(true);
        }
        else if (now - playback.Start >= 2000)
        {
            CancelReplacement(playback, "new song did not start within two seconds");
        }
    }

    [StructLayout(LayoutKind.Auto)]
    private unsafe struct VoiceMatch
    {
        public int Count;
        public SoundData* Unique;

        public void Add(SoundData* sound)
        {
            ++Count;
            Unique = Count == 1 ? sound : null;
        }
    }

    private unsafe static (VoiceMatch First, VoiceMatch Second) FindPlaying(string? first, string? second = null)
    {
        var manager = SoundManager.Instance();
        if (manager == null || manager->SoundDataPool == null)
        {
            return default;
        }

        int maxLength = Math.Max(first?.Length ?? 0, second?.Length ?? 0);
        Span<char> buffer = maxLength <= 512 ? stackalloc char[maxLength] : new char[maxLength];
        VoiceMatch firstMatch = default, secondMatch = default;
        foreach (ref var entry in manager->SoundDataPool->Entries)
        {
            fixed (SoundData* sound = &entry)
            {
                var resource = sound->SoundResourceHandle;
                if (!sound->IsActive || sound->SoundNumber != 0 || resource == null || !Encoding.UTF8.TryGetChars(resource->FileName.AsSpan(), buffer, out int length))
                {
                    continue;
                }

                var name = buffer[..length];
                bool matchesFirst = first != null && SameFile(name, first);
                bool matchesSecond = second != null && SameFile(name, second);
                if ((!matchesFirst && !matchesSecond) || !sound->IsPlaying())
                {
                    continue;
                }

                if (matchesFirst)
                {
                    firstMatch.Add(sound);
                }

                if (matchesSecond)
                {
                    secondMatch.Add(sound);
                }
            }
        }

        return (firstMatch, secondMatch);
    }

    private void RemoveEffectHandle(ref nint handle)
    {
        var effect = Interlocked.Exchange(ref handle, 0);
        if (effect != 0)
        {
            _remove!(effect, 1);
        }
    }

    private unsafe void CancelReplacement(Playback pending, string reason)
    {
        RemoveEffectHandle(ref _ownedEffect);
        var voice = FindPlaying(pending.Target).First.Unique;
        if (voice != null)
        {
            voice->Stop(0);
        }

        _ownedEffect = Interlocked.Exchange(ref _retiringEffect, 0);
        _playback = _retiringPlayback;
        _retiringPlayback = null;
        pending.Started.TrySetResult(false);
        _logger.LogTrace("[MUSIC] Cancelled replacement actor: {actor:X} reason: {reason}", pending.Actor, reason);
    }

    private unsafe void EndPlayback(string reason)
    {
        if (_playback is not { } playback)
        {
            return;
        }

        if (!playback.Started.Task.IsCompleted)
        {
            CancelReplacement(playback, reason);
            if (_playback is not { } previous)
            {
                return;
            }

            playback = previous;
        }

        _playback = null;
        RemoveEffectHandle(ref _ownedEffect);
        RemoveEffectHandle(ref _retiringEffect);
        var voice = FindPlaying(playback.Target).First.Unique;
        if (voice != null)
        {
            voice->Stop(0);
        }

        playback.Started.TrySetResult(false);
        _logger.LogTrace("[MUSIC] Released replacement actor: {actor:X} reason: {reason}", playback.Actor, reason);
    }
}