using Dalamud.Hooking;
using Dalamud.Utility.Signatures;
using FFXIVClientStructs.FFXIV.Client.Sound;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;

namespace MareSynchronos.Interop;

// This maps the player's animation's avfx to the sound it started
// This gives us the handle to the playing sound to be able to stop it later

// Credits to Penumbra and Ottermandias for a lot of this code
// https://github.com/xivdev/Penumbra/blob/testing/Penumbra/Interop/Hooks/Animation/ApricotListenerSoundPlay.cs
// https://github.com/xivdev/Penumbra/blob/testing/Penumbra/Interop/VolatileOffsets.cs

public sealed partial class ExperimentalMusic
{
    // The AVFX sound emitter owns the pending cue time and the sound handle its destructor stops
    [StructLayout(LayoutKind.Explicit)]
    private unsafe struct SoundEmitter
    {
        [FieldOffset(0x1F8)] public nint Instance;
        [FieldOffset(0x238)] public SoundDefinition* Definition;
        [FieldOffset(0x254)] public float PlayTime;
        [FieldOffset(0x300)] public SoundData* Clip;
    }

    [StructLayout(LayoutKind.Explicit)]
    private unsafe struct SoundDefinition
    {
        [FieldOffset(0x38)] public byte* Path;
    }

    private delegate nint PlayCue(nint emitter, nint context, float elapsed);
    // Include the emitter field offsets so the hook stays disabled if those offsets change
    [Signature("4C 8B DC 56 48 81 EC ?? ?? ?? ?? F3 0F 10 89 54 02 00 00 0F 57 C0 0F 2F C8 48 8B F1 0F 82 ?? ?? ?? ?? 48 8B 81 F8 01 00 00 "
        + "F3 0F 5C CA F3 0F 11 89 54 02 00 00 0F B7 90 A8 04 00 00 66 C1 EA 0D F6 C2 01 0F 84 ?? ?? ?? ?? 49 89 5B 10 49 89 7B 20 4D 89 63 F0 4D 89 6B E8 4D 89 73 E0 E8 ?? ?? ?? ?? "
        + "48 8B 86 F8 01 00 00 48 8B BE 58 02 00 00 48 8B 98 70 02 00 00 48 8B 86 38 02 00 00 44 8B 60 30 4C 8B 68 38", DetourName = nameof(OnPlayCue))]
    private readonly Hook<PlayCue>? _playCue;

    private delegate nint DestroyEmitter(nint emitter);
    [Signature("40 53 48 83 EC 20 48 8D 05 ?? ?? ?? ?? 48 8B D9 48 89 01 E8 ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 83 B8 90 2B 00 00 00 74 ?? 48 89 7C 24 30 48 8B BB 00 03 00 00",
        DetourName = nameof(OnDestroyEmitter))]
    private readonly Hook<DestroyEmitter>? _destroyEmitter;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            _interop.InitializeFromAttributes(this);
            if (_playCue == null || _destroyEmitter == null)
            {
                throw new InvalidOperationException("Could not resolve both AVFX sound hooks");
            }

            _ = _pairManager.Value; // need the pair manager before AVFX hooks run
            _destroyEmitter.Enable();
            _playCue.Enable();
            _clientState.TerritoryChanged += OnTerritoryChanged; //trying this
            _clientState.Logout += OnLogout;
            Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => UpdateBpmPlayback());
            Mediator.Subscribe<PenumbraModOptionChangedMessage>(this, _ => OnTrackSelection());
            Mediator.Subscribe<PenumbraModSettingChangedMessage>(this, _ => OnTrackSelection());
            _ready = true;
            _logger.LogTrace("[MUSIC] AVFX sound routing ready");
        }
        catch (Exception ex)
        {
            _playCue?.Dispose();
            _destroyEmitter?.Dispose();
            _logger.LogTrace(ex, "[MUSIC] AVFX sound routing unavailable");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return _framework.RunOnFrameworkThread(Stop);
    }

    private void Stop()
    {
        Mediator.UnsubscribeAll(this);
        _clientState.Logout -= OnLogout;
        _clientState.TerritoryChanged -= OnTerritoryChanged;
        lock (_gate)
        {
            _ready = false;
            // During game shutdown Dalamud can run the callback on the caller's thread
            if (_framework.IsInFrameworkUpdateThread)
            {
                foreach (var cue in _emitters.Values.Concat(_localCues.Values))
                {
                    ResumeSongPlayback(cue);
                }
            }

            foreach (var pair in _pairs.Values)
            {
                pair.Current = null;
            }

            _localCues.Clear();
            _pairs.Clear();
            _pairsByActor.Clear();
            _emitters.Clear();
        }

        _playCue?.Dispose();
        _destroyEmitter?.Dispose();
    }

    private void OnLogout(int type, int code) => ClearLocalCues();
    private void OnTerritoryChanged(uint territory) => ClearLocalCues();

    private void ClearLocalCues()
    {
        lock (_gate)
        {
            _localCues.Clear();
        }
    }

    // Native playback can start or finish without the AVFX emitter being replaced
    private unsafe void UpdateBpmPlayback()
    {
        lock (_gate)
        {
            foreach (var cue in _emitters.Values)
            {
                if (cue.Pair?.Current != cue)
                {
                    continue;
                }

                var clip = ((SoundEmitter*)cue.Emitter)->Clip;
                cue.Pair.Owner.SetBpmPlaying(clip != null && clip->IsPlaying());
            }
        }
    }

    private unsafe nint OnPlayCue(nint address, nint context, float elapsed)
    {
        var emitter = (SoundEmitter*)address;
        try
        {
            // Emitter +0x254 holds the cue timer. A negative value skips playback
            // Emitter +0x1F8 points to the instance. As in Penumbra, only look up the owner when bit 13 (0x2000) is set in the 16 bit flags at instance +0x4A8
            if (emitter != null && emitter->PlayTime >= 0 && _ready && emitter->Instance != 0 && (*(ushort*)(emitter->Instance + 0x4A8) & (1 << 13)) != 0
                && emitter->Definition != null && emitter->Definition->Path != null)
            {
                var path = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(emitter->Definition->Path);
                var name = path[(path.LastIndexOf((byte)'/') + 1)..];
                // The shortest matching filename is bpm.scd, with a 3 byte prefix and a 4 byte extension
                bool isBpm = name.Length >= 7 && System.Text.Ascii.EqualsIgnoreCase(name[..3], "bpm"u8);
                if (name.Length >= 4 && System.Text.Ascii.EqualsIgnoreCase(name[^4..], ".scd"u8))
                {
                    // Instance +0x270 holds the listener pointer passed to sound playback
                    var listener = *(nint*)(emitter->Instance + 0x270);
                    if (listener != 0)
                    {
                        // Virtual function slot 1 returns the caster when the listener can supply one
                        var caster = (*(delegate* unmanaged<nint, nint>**)listener)[1](listener);
                        if (caster == 0)
                        {
                            // On a VFX listener, the field after the vtable pointer (listener +0x08) is the draw object used to look up the actor
                            caster = _penumbra.GetActorFromDrawObject(((nint*)listener)[1]);
                        }

                        if (caster != 0)
                        {
                            RecordEmitter(caster, emitter, path, isBpm);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "[MUSIC] Could not route AVFX cue");
        }

        return _playCue!.OriginalDisposeSafe(address, context, elapsed);
    }

    private unsafe void RecordEmitter(nint actor, SoundEmitter* emitter, ReadOnlySpan<byte> gamePath, bool isBpm)
    {
        lock (_gate)
        {
            if (!_ready)
            {
                return;
            }

            if (DalamudUtilService.IsLocalPlayerAddress(actor))
            {
                if (!_localCues.ContainsKey((nint)emitter))
                {
                    _localCues.Add((nint)emitter, new(null, (nint)emitter, System.Text.Encoding.UTF8.GetString(gamePath), isBpm));
                }

                return;
            }

            if (_emitters.TryGetValue((nint)emitter, out var existing))
            {
                if (existing.Pending)
                {
                    emitter->PlayTime = -1;
                }

                return;
            }

            if (!_pairsByActor.TryGetValue(actor, out var pair) || (isBpm && emitter->Clip != null))
            {
                return;
            }

            // Reuse the registered path so observing an ordinary sound does not allocate a string
            Span<char> buffer = gamePath.Length <= 260 ? stackalloc char[gamePath.Length] : new char[gamePath.Length];
            int length = System.Text.Encoding.UTF8.GetChars(gamePath, buffer);
            string? djPath = null;
            if (pair.Owner == _pairManager.Value.ActiveDj && _logger.IsEnabled(LogLevel.Trace)) // Only format the incoming path for the selected DJ trace
            {
                djPath = buffer[..length].ToString();
                _logger.LogTrace("[MUSIC] Manual DJ AVFX cue uid: {uid} actor: {actor:X} emitter: {emitter:X} path: {path} enabled: {enabled}",
                    pair.Owner.UserData.UID, actor, (nint)emitter, djPath, Enabled);
            }

            if (!pair.Paths.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(buffer[..length], out var path, out var file))
            {
                if (djPath != null)
                {
                    _logger.LogTrace("[MUSIC] Manual DJ AVFX unregistered path uid: {uid} emitter: {emitter:X} path: {path}", pair.Owner.UserData.UID, (nint)emitter, djPath);
                }

                return;
            }

            // We must observe mapped effects before DJ selection so the first swap can use the live emitter
            var cue = new Cue(pair, (nint)emitter, path, isBpm);
            _emitters.Add(cue.Emitter, cue);
            if (!isBpm)
            {
                if (_logger.IsEnabled(LogLevel.Trace)) // Only format the pair identity for the capture trace
                {
                    _logger.LogTrace("[MUSIC] Captured non-BPM emitter pair: {pair} actor: {actor:X} emitter: {emitter:X} path: {path} file: {file} enabled: {enabled}",
                        pair.Owner.PairUIDName, actor, cue.Emitter, path, file, Enabled);
                }

                return;
            }

            bool enabled = Enabled;
            _logger.LogTrace("[MUSIC] Captured actor: {actor:X} file: {file} enabled: {enabled}", actor, file, enabled);
            var previous = pair.Current;
            pair.Current = cue;

            // Keep the live emitter for the next song change even if the game starts this track
            // We need this in case we toggle the feature off/on
            if (!enabled)
            {
                if (previous != null)
                {
                    RemoveCue(previous);
                }

                return;
            }

            if (previous == null)
            {
                ScheduleCuePlayback(cue);

                return;
            }

            // The AVFX callback can run on a worker. Stop on the framework before counting the three ticks
            cue.Pending = true;
            emitter->PlayTime = -1;
            _ = _framework.RunOnTick(() =>
            {
                lock (_gate)
                {
                    RemoveCue(previous, stopPlayback: true);
                    if (pair.Current == cue && cue.Revision == 0)
                    {
                        ScheduleCuePlayback(cue);
                    }
                }
            }, delayTicks: 1);
        }
    }

    private nint OnDestroyEmitter(nint emitter)
    {
        lock (_gate)
        {
            _localCues.Remove(emitter);
            if (_emitters.TryGetValue(emitter, out var cue))
            {
                RemoveCue(cue);
                if (cue.IsBpm || cue.Pending)
                {
                    _logger.LogTrace("[MUSIC] Emitter ended actor: {actor:X} path: {path}", cue.Pair?.Actor, cue.Path);
                }
            }
        }

        return _destroyEmitter!.OriginalDisposeSafe(emitter);
    }

    private void RemoveCue(Cue cue, bool stopPlayback = false)
    {
        if (_emitters.GetValueOrDefault(cue.Emitter) != cue)
        {
            return;
        }

        _emitters.Remove(cue.Emitter);
        if (cue.Pair?.Current == cue)
        {
            cue.Pair.Current = null;
        }

        if (stopPlayback && Enabled && (cue.IsBpm || cue.Pair?.Owner == _pairManager.Value.ActiveDj))
        {
            StopEmitterClip(cue.Emitter);
        }
    }

    private static unsafe void ResumeSongPlayback(Cue cue)
    {
        if (!cue.Pending)
        {
            return;
        }

        cue.Pending = false;
        var emitter = (SoundEmitter*)cue.Emitter;
        if (emitter->Clip == null)
        {
            // Let the existing AVFX resolve the SCD through the actor's current Penumbra collection
            emitter->PlayTime = 0;
        }
    }

    private static unsafe void StopEmitterClip(nint address)
    {
        var emitter = (SoundEmitter*)address;
        var clip = emitter->Clip;
        emitter->Clip = null;
        if (clip != null)
        {
            clip->Stop(0);
        }
    }
}