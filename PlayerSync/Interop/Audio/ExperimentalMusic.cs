using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Dalamud.Utility.Signatures;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.MareConfiguration;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.Configuration;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace MareSynchronos.Interop;

public sealed partial class ExperimentalMusic : IHostedService, IMediatorSubscriber, IDisposable
{
    private sealed class PairPlaybackState(Guid collection, Pair owner, IGameObject actor, Dictionary<string, string> paths)
    {
        public readonly Guid Collection = collection;
        public readonly Pair Owner = owner;
        public readonly nint Actor = actor.Address;
        public readonly ushort Index = actor.ObjectIndex;
        public readonly ulong ObjectId = actor.GameObjectId;
        public Dictionary<string, string> Paths = paths;
        public volatile HashSet<string>? Effects;
        public Cue? Current;
        public (Cue? Source, ushort Emote, int Slot, ushort Timeline) MutedPerformance;

        public void ClearPlayback()
        {
            Current = null;
            MutedPerformance = default;
            Owner.SetDjPlaying(false);
        }
    }

    private class Cue(PairPlaybackState? pair, nint address, string path)
    {
        public readonly PairPlaybackState? Pair = pair;
        public readonly nint Address = address;
        public readonly string Path = path;
        public bool Playing = true;
        public int Revision;
        public bool Pending;
        public bool Suppressed;
    }

    // Include the emitter field offsets so the hook stays disabled if those offsets change
    private delegate nint PlayCue(nint emitter, nint context, float elapsed);
    [Signature("4C 8B DC 56 48 81 EC ?? ?? ?? ?? F3 0F 10 89 54 02 00 00 0F 57 C0 0F 2F C8 48 8B F1 0F 82 ?? ?? ?? ?? 48 8B 81 F8 01 00 00 "
        + "F3 0F 5C CA F3 0F 11 89 54 02 00 00 0F B7 90 A8 04 00 00 66 C1 EA 0D F6 C2 01 0F 84 ?? ?? ?? ?? 49 89 5B 10 49 89 7B 20 4D 89 63 F0 4D 89 6B E8 4D 89 73 E0 E8 ?? ?? ?? ?? "
        + "48 8B 86 F8 01 00 00 48 8B BE 58 02 00 00 48 8B 98 70 02 00 00 48 8B 86 38 02 00 00 44 8B 60 30 4C 8B 68 38", DetourName = nameof(OnPlayCue))]
    private readonly Hook<PlayCue>? _playCue;

    private delegate nint DestroyEmitter(nint emitter);
    [Signature("40 53 48 83 EC 20 48 8D 05 ?? ?? ?? ?? 48 8B D9 48 89 01 E8 ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 83 B8 90 2B 00 00 00 74 ?? 48 89 7C 24 30 48 8B BB 00 03 00 00", DetourName = nameof(OnDestroyEmitter))]
    private readonly Hook<DestroyEmitter>? _destroyEmitter;

    private unsafe delegate void UpdateTimelineSound(TimelineSound* clip, float elapsed, byte advancing);
    [Signature("48 63 81 C0 00 00 00 48 83 BC C1 A0 00 00 00 00 0F 85 ?? ?? ?? ?? C3", DetourName = nameof(OnUpdateTimelineSound))]
    private readonly Hook<UpdateTimelineSound>? _updateTimelineSound;

    // Penumbra hooks this entry point as ScheduleClipUpdate to select the owning actor's collection
    private unsafe delegate void PlayTimelineSound(TimelineSound* clip);
    [Signature("40 53 55 56 57 48 81 EC ?? ?? ?? ?? 48 8B F9", DetourName = nameof(OnPlayTimelineSound), Fallibility = Fallibility.Fallible)]
    private readonly Hook<PlayTimelineSound>? _playTimelineSound = null;

    // Both Apricot render passes test the alpha at color + 0x3C before drawing
    private delegate void PrepareEffect(nint instance, byte pass);
    [Signature("88 54 24 10 53 57 48 83 EC 38 B8 00 10 00 00 0F B6 DA 48 8B F9 66 85 81 A8 04 00 00 0F 85 ?? ?? ?? ?? 48 8B 81 28 02 00 00 48 85 C0 0F 84 ?? ?? ?? ?? " +
        "F3 0F 10 05 ?? ?? ?? ?? 0F 2F 40 3C", DetourName = nameof(OnPrepareEffect))]
    private readonly Hook<PrepareEffect>? _prepareEffect;

    private delegate void DrawEffect(nint instance);
    [Signature("41 56 48 83 EC 30 B8 00 10 00 00 4C 8B F1 66 85 81 A8 04 00 00 75 ?? 48 8B 81 28 02 00 00 48 85 C0 74 ?? F3 0F 10 05 ?? ?? ?? ?? 0F 2F 40 3C", DetourName = nameof(OnDrawEffect))]
    private readonly Hook<DrawEffect>? _drawEffect;

    [Signature("48 8D 05 ?? ?? ?? ?? 48 8B D9 48 89 01 48 8D 41 10 B9 03 00 00 00 48 8D", ScanType = ScanType.StaticAddress, Fallibility = Fallibility.Fallible)]
    private readonly nint _actorListener = 0;

    [Signature("48 8D 05 ?? ?? ?? ?? 48 89 87 90 00 00 00 48 8D 05 ?? ?? ?? ?? 66 C7 87 4C 02 00 00", ScanType = ScanType.StaticAddress, Fallibility = Fallibility.Fallible)]
    private readonly nint _sceneListener = 0;

    private readonly IpcCallerPenumbra _penumbra;
    private readonly ILogger<ExperimentalMusic> _logger;
    private readonly IFramework _framework;
    private readonly IGameInteropProvider _gameInteropProvider;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly IClientState _clientState;
    private readonly MareConfigService _configService;
    private readonly PerformanceConfigurationManager _performanceConfigurationManager;
    private readonly Lazy<PairManager> _pairManager;
    private readonly IpcCallerGlamourer _glamourer;
    private readonly MareMediator _mareMediator;

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, PairPlaybackState> _pairs = [];
    private readonly ConcurrentDictionary<nint, PairPlaybackState> _pairsByActor = new();
    private readonly Dictionary<int, PairPlaybackState> _pairsByIndex = [];
    private readonly Dictionary<nint, Cue> _emitters = [];
    private readonly Dictionary<nint, Cue> _localCues = [];
    private bool _initialized;
    private volatile bool _ready;

    public ExperimentalMusic(IpcCallerPenumbra penumbra, ILogger<ExperimentalMusic> logger, IFramework framework, DalamudUtilService dalamudUtil, IGameInteropProvider gameInteropProvider,
        IClientState clientState, MareConfigService config, Lazy<PairManager> pairManager, IpcCallerGlamourer glamourer, MareMediator mediator,
        PerformanceConfigurationManager performanceConfigurationManager)
    {
        _penumbra = penumbra;
        _logger = logger;
        _framework = framework;
        _dalamudUtil = dalamudUtil;
        _clientState = clientState;
        _configService = config;
        _performanceConfigurationManager = performanceConfigurationManager;
        _pairManager = pairManager;
        _glamourer = glamourer;
        _mareMediator = mediator;
        _gameInteropProvider = gameInteropProvider;
    }

    public MareMediator Mediator => _mareMediator;

    public bool HooksEnabled => _ready && !_configService.Current.ExperimentalAudioHooksDisabled;
    public bool ShouldMuteDj(Pair pair) => Enabled && _configService.Current.MuteSyncDjAudio && _pairManager.Value.IsDj(pair);

    private bool Enabled => _ready && _configService.Current.ExperimentalAudioEnabled;
    private bool AutoPlayLocalSong => Enabled && _configService.Current.AutoPlaySongOnTrackSelection && _glamourer.AutoReloadGearEnabled && _penumbra.APIAvailable;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_configService.Current.ExperimentalAudioHooksDisabled)
        {
            Start();
        }

        return Task.CompletedTask;
    }

    public void UpdateHooks()
    {
        _dalamudUtil.EnsureIsOnFramework();
        bool enable = !_configService.Current.ExperimentalAudioHooksDisabled;
        if (_ready == enable)
        {
            return;
        }

        if (enable)
        {
            Start();
        }
        else
        {
            Stop();
        }

        Mediator.Publish(new ExperimentalAudioHooksChangedMessage());
    }

    private void Start()
    {
        try
        {
            if (!_initialized)
            {
                _initialized = true;
                _gameInteropProvider.InitializeFromAttributes(this);
            }

            if (_playCue == null || _destroyEmitter == null)
            {
                _logger.LogTrace("[MUSIC] AVFX sound routing unavailable");

                return;
            }

            _ = _pairManager.Value; // Resolve the pair manager before enabling AVFX hooks
            _destroyEmitter.Enable();
            _playCue.Enable();
            _clientState.TerritoryChanged += OnTerritoryChanged;
            _clientState.Logout += OnLogout;
            Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => UpdateDjPlayback());
            Mediator.Subscribe<PenumbraModOptionChangedMessage>(this, _ => OnTrackSelection());
            Mediator.Subscribe<PenumbraModSettingChangedMessage>(this, _ => OnTrackSelection());
            _ready = true;
            _logger.LogTrace("[MUSIC] AVFX sound routing ready");
        }
        catch (Exception ex)
        {
            Stop();
            _logger.LogWarning(ex, "[MUSIC] AVFX sound routing unavailable");

            return;
        }

        UpdateVisualSuppression();
        if (_updateTimelineSound != null && _playTimelineSound != null)
        {
            try
            {
                _updateTimelineSound.Enable();
                _playTimelineSound.TrySetEnabled(true, _logger);
                _logger.LogTrace("[MUSIC] C063 sound routing ready");
            }
            catch (Exception ex)
            {
                _logger.LogTrace(ex, "[MUSIC] C063 unavailable, retaining normal redraws for timeline sounds");
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return _dalamudUtil.RunCleanupAsync(Stop, cancellationToken);
    }

    public void Dispose()
    {
        _prepareEffect?.Dispose();
        _drawEffect?.Dispose();
        _playTimelineSound?.Dispose();
        _updateTimelineSound?.Dispose();
        _playCue?.Dispose();
        _destroyEmitter?.Dispose();
    }

    // A failed swap leaves the caller responsible for the normal redraw
    public unsafe bool RegisterPairOnFramework(Guid collection, Pair owner, IGameObject actor, Dictionary<string, string>? paths, HashSet<string>? songSwaps, HashSet<string>? effects)
    {
        _dalamudUtil.EnsureIsOnFramework();
        lock (_gate)
        {
            if (!HooksEnabled || (paths == null && effects == null) || !owner.IsVisible)
            {
                RemovePairOnFramework(collection);

                return songSwaps == null;
            }

            paths ??= new(StringComparer.OrdinalIgnoreCase);
            _pairs.TryGetValue(collection, out var pair);
            if (pair != null && (pair.Owner != owner || pair.Actor != actor.Address || pair.Index != actor.ObjectIndex || pair.ObjectId != actor.GameObjectId))
            {
                RemovePairOnFramework(collection);
                pair = null;
            }

            if (pair == null)
            {
                pair = new(collection, owner, actor, paths) { Effects = effects };
                // An actor address or object table slot can be reused before the old pair is cleaned up
                foreach (var previousPair in _pairs.Values)
                {
                    if (previousPair.Actor == pair.Actor || previousPair.Index == pair.Index)
                    {
                        RemovePairOnFramework(previousPair.Collection);
                    }
                }

                _pairs[collection] = pair;
                _pairsByActor[pair.Actor] = pair;
                _pairsByIndex[pair.Index] = pair;

                if (_logger.IsEnabled(LogLevel.Trace)) // Collect registered song paths only for the trace
                {
                    var songs = paths.Select(entry => $"{entry.Key} -> {entry.Value}");
                    _logger.LogTrace("[MUSIC] Registered actor: {actor:X} collection: {collection} songs: {paths}", actor.Address, collection, string.Join(", ", songs));
                }

                return songSwaps == null;
            }

            pair.Paths = paths;
            pair.Effects = effects;
            if (pair.Current is { } current && !paths.ContainsKey(current.Path))
            {
                RemoveCue(current, stopPlayback: true);
            }

            if (songSwaps == null)
            {
                return true;
            }

            if (!Enabled || pair.Current is not { } cue || cue is TimelineCue { Live: false } || !songSwaps.Contains(cue.Path) || !_performanceConfigurationManager.IsDjSound(cue.Path))
            {
                return false;
            }

            if (cue is not TimelineCue)
            {
                // An AVFX emitter can outlast the sound it played
                var clip = ((SoundEmitter*)cue.Address)->Clip;
                if (clip == null ? !cue.Pending : !clip->IsPlaying() && !clip->GetIsLoadingSoundResource())
                {
                    return false;
                }
            }

            ScheduleCuePlayback(cue, paths[cue.Path]);

            return true;
        }
    }

    // sound changes can leave the filtered Penumbra mappings identical
    public void UpdateMutedPaths(Guid collection, Pair owner, Dictionary<string, string> paths)
    {
        lock (_gate)
        {
            if (_pairs.TryGetValue(collection, out var pair) && pair.Owner == owner)
            {
                pair.Paths = paths;
                if (pair.Current is { } cue && !paths.ContainsKey(cue.Path))
                {
                    RemoveCue(cue);
                }
            }
        }
    }

    public void RemovePairOnFramework(Guid collection, bool resumeNativePlayback = false)
    {
        _dalamudUtil.EnsureIsOnFramework();
        lock (_gate)
        {
            if (!_pairs.Remove(collection, out var pair))
            {
                return;
            }

            _pairsByActor.TryRemove(pair.Actor, out _);
            _pairsByIndex.Remove(pair.Index);
            pair.ClearPlayback();
            foreach (var cue in _emitters.Values)
            {
                if (cue.Pair == pair)
                {
                    if (resumeNativePlayback)
                    {
                        ResumeSongPlayback(cue);
                    }

                    RemoveCue(cue, stopPlayback: !resumeNativePlayback);
                }
            }
        }
    }

    public HashSet<string>? ExcludeSongSwapsFromRedraw(Guid collection, HashSet<string> changes, IReadOnlyDictionary<string, string> incomingFileMappings)
    {
        lock (_gate)
        {
            if (!Enabled || !_pairs.TryGetValue(collection, out var pair))
            {
                return null;
            }

            HashSet<string>? swaps = null;
            foreach (var path in changes)
            {
                if (pair.Paths.ContainsKey(path) && incomingFileMappings.ContainsKey(path) && _performanceConfigurationManager.IsDjSound(path))
                {
                    swaps ??= new(StringComparer.OrdinalIgnoreCase);
                    swaps.Add(path);
                }
            }

            if (swaps == null)
            {
                return null;
            }

            // Skip only explicitly recognized songs, and only if one is playing through a supported cue
            var cue = pair.Current;
            if (cue == null || (!cue.Playing && !cue.Pending) || !swaps.Contains(cue.Path) || (cue is TimelineCue timeline && (!timeline.Live || pair.Owner.IsDjAudioFiltered || ShouldMuteDj(pair.Owner))))
            {
                _logger.LogTrace("[MUSIC] No live song cue, retaining redraw actor: {actor:X} active path: {path}", pair.Actor, cue?.Path);

                return null;
            }

            changes.ExceptWith(swaps);
            _logger.LogTrace("[MUSIC] Replaced song mappings: {removed} actor: {actor:X} path: {path} remaining changes: {remaining}", swaps.Count, pair.Actor, cue.Path, changes.Count);

            return swaps;
        }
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
            if (!_dalamudUtil.IsGameUnloading && _framework.IsInFrameworkUpdateThread)
            {
                foreach (var cue in _emitters.Values.Concat(_localCues.Values))
                {
                    ResumeSongPlayback(cue);
                }
            }

            foreach (var pair in _pairs.Values)
            {
                pair.ClearPlayback();
            }

            _localCues.Clear();
            _pairs.Clear();
            _pairsByActor.Clear();
            _pairsByIndex.Clear();
            _emitters.Clear();
        }

        _playTimelineSound.TrySetEnabled(false, _logger);
        _updateTimelineSound.TrySetEnabled(false, _logger);
        _prepareEffect.TrySetEnabled(false, _logger);
        _drawEffect.TrySetEnabled(false, _logger);
        _playCue.TrySetEnabled(false, _logger);
        _destroyEmitter.TrySetEnabled(false, _logger);
    }

    private void OnTrackSelection()
    {
        lock (_gate)
        {
            if (_localCues.Count == 0)
            {
                return;
            }
        }

        // Glamourer's gear reapply already triggers the normal outgoing character update
        bool autoplay = AutoPlayLocalSong;
        _logger.LogTrace("[MUSIC] Local selection enabled: {enabled} live mode: {live} auto reload gear: {reload} checking playback: {autoplay}",
            Enabled, _configService.Current.AutoPlaySongOnTrackSelection, _glamourer.AutoReloadGearEnabled, autoplay);
        if (autoplay)
        {
            _ = _framework.RunOnTick(RefreshLocalSongs, delayTicks: 1, cancellationToken: _dalamudUtil.ApplicationStopping);
        }
    }

    private unsafe void RefreshLocalSongs()
    {
        if (!AutoPlayLocalSong || _dalamudUtil.IsZoning || _dalamudUtil.GetPlayerCharacter() is not { } player)
        {
            return;
        }

        Cue[] cues;
        lock (_gate)
        {
            cues = [.. _localCues.Values];
        }

        foreach (var cue in cues)
        {
            try
            {
                var file = _penumbra.ResolveGameObjectPath(cue.Path, player.ObjectIndex);
                if (!Path.IsPathFullyQualified(file))
                {
                    continue;
                }

                lock (_gate)
                {
                    if (_localCues.GetValueOrDefault(cue.Address) != cue || !_performanceConfigurationManager.IsDjSound(cue.Path))
                    {
                        continue;
                    }

                    string previous;
                    if (cue is TimelineCue timeline)
                    {
                        if (!timeline.Live)
                        {
                            continue;
                        }

                        previous = timeline.Target ?? timeline.File;
                    }
                    else
                    {
                        var clip = ((SoundEmitter*)cue.Address)->Clip;
                        if (clip == null || !clip->IsPlaying() || clip->SoundResourceHandle == null)
                        {
                            continue;
                        }

                        previous = System.Text.Encoding.UTF8.GetString(clip->SoundResourceHandle->FileName.AsSpan());
                    }

                    if (!Path.IsPathFullyQualified(previous) || string.Equals(Path.GetFullPath(previous), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    _logger.LogTrace("[MUSIC] Local selection path: {path} previous: {previous} file: {file}", cue.Path, previous, file);
                    ScheduleCuePlayback(cue, file);
                }
            }
            catch (Exception ex)
            {
                _logger.LogTrace(ex, "[MUSIC] Could not check local track path: {path}", cue.Path);
            }
        }
    }

    private unsafe void ScheduleCuePlayback(Cue cue, string? file = null)
    {
        cue.Pending = true;
        cue.Playing = true;
        if (cue is TimelineCue timeline)
        {
            timeline.Target = file;
            timeline.Verifying = false;
            _logger.LogTrace("[MUSIC] C063 queued actor: {actor:X} path: {path} target: {target}", cue.Pair?.Actor, cue.Path, file);
        }
        else
        {
            ((SoundEmitter*)cue.Address)->PlayTime = -1;
            if (file != null)
            {
                _logger.LogTrace("[MUSIC] Swapping AVFX actor: {actor:X} path: {path} target: {target}", cue.Pair?.Actor, cue.Path, file);
                StopEmitterClip(cue.Address);
            }
        }

        int revision = ++cue.Revision;
        _ = _framework.RunOnTick(() => ResumeCueOnFramework(cue, revision), delayTicks: 3, cancellationToken: _dalamudUtil.ApplicationStopping);
    }

    private bool IsCueCurrent(Cue cue, int revision)
    {
        if (!_ready || cue.Revision != revision)
        {
            return false;
        }

        if (cue.Pair == null)
        {
            return _localCues.GetValueOrDefault(cue.Address) == cue;
        }

        return cue == cue.Pair.Current;
    }

    private void ResumeCueOnFramework(Cue cue, int revision)
    {
        lock (_gate)
        {
            if (!IsCueCurrent(cue, revision))
            {
                return;
            }

            if (cue.Pair == null)
            {
                ResumeSongPlayback(cue);
                _logger.LogTrace("[MUSIC] Rearmed local sound path: {path}", cue.Path);

                return;
            }
        }

        var pair = cue.Pair;
        bool valid = false;
        try
        {
            var actor = _dalamudUtil.GetCharacterFromObjectTableByIndex(pair.Index);
            valid = actor?.Address == pair.Actor && actor.GameObjectId == pair.ObjectId && _penumbra.UsesCollectionOnFramework(pair.Index, pair.Collection);
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "[MUSIC] Could not verify actor: {actor:X} path: {path}", pair.Actor, cue.Path);
        }

        lock (_gate)
        {
            // The cue can end while checking the collection
            if (!IsCueCurrent(cue, revision))
            {
                return;
            }

            if (valid)
            {
                // Keep the emitter silent until the muted mappings are applied
                if (Enabled && _configService.Current.MuteSyncDjAudio && cue is not TimelineCue)
                {
                    cue.Pending = false;
                    cue.Suppressed = true;
                    cue.Playing = false;
                    RememberPerformance(pair, cue);
                    pair.Owner.SetDjPlaying(true);

                    return;
                }

                ResumeSongPlayback(cue);
            }
            else
            {
                RemovePairOnFramework(pair.Collection, resumeNativePlayback: true);
            }

            _logger.LogTrace("[MUSIC] Rearmed sound actor: {actor:X} path: {path} tracking: {tracking}", pair.Actor, cue.Path, valid);
        }
    }
}