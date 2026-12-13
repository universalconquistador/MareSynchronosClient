using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.MareConfiguration;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.Interop;

public sealed partial class ExperimentalMusic : IHostedService, IMediatorSubscriber
{
    private sealed class PairPlaybackState(Guid collection, Pair owner, IGameObject actor, Dictionary<string, string> paths)
    {
        public readonly Guid Collection = collection;
        public readonly Pair Owner = owner;
        public readonly nint Actor = actor.Address;
        public readonly ushort Index = actor.ObjectIndex;
        public readonly ulong ObjectId = actor.GameObjectId;
        public Dictionary<string, string> Paths = paths;
        public Cue? Current
        {
            get;
            set
            {
                field = value;
                if (value == null)
                {
                    Owner.SetBpmPlaying(false);
                }
            }
        }
    }

    private sealed class Cue(PairPlaybackState? pair, nint emitter, string path, bool isBpm)
    {
        public readonly PairPlaybackState? Pair = pair;
        public readonly nint Emitter = emitter;
        public readonly string Path = path;
        public readonly bool IsBpm = isBpm;
        public int Revision;
        public bool Pending;
    }

    private readonly IpcCallerPenumbra _penumbra;
    private readonly ILogger<ExperimentalMusic> _logger;
    private readonly IFramework _framework;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly IGameInteropProvider _interop;
    private readonly IClientState _clientState;
    private readonly MareConfigService _configService;
    private readonly Lazy<PairManager> _pairManager;
    private readonly IpcCallerGlamourer _glamourer;
    private readonly MareMediator _mareMediator;

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, PairPlaybackState> _pairs = [];
    private readonly Dictionary<nint, PairPlaybackState> _pairsByActor = [];
    private readonly Dictionary<nint, Cue> _emitters = [];
    private readonly Dictionary<nint, Cue> _localCues = [];
    private volatile bool _ready;

    public ExperimentalMusic(IpcCallerPenumbra penumbra, ILogger<ExperimentalMusic> logger, IFramework framework, DalamudUtilService dalamudUtil, IGameInteropProvider interop,
        IClientState clientState, MareConfigService config, Lazy<PairManager> pairManager, IpcCallerGlamourer glamourer, MareMediator mediator)
    {
        _penumbra = penumbra;
        _logger = logger;
        _framework = framework;
        _dalamudUtil = dalamudUtil;
        _interop = interop;
        _clientState = clientState;
        _configService = config;
        _pairManager = pairManager;
        _glamourer = glamourer;
        _mareMediator = mediator;
    }

    public MareMediator Mediator => _mareMediator;

    private bool Enabled => _ready && _configService.Current.UseExperimentalAudio && _configService.Current.UseExperimentalRedrawHandler;
    private bool AutoPlayLocalSong => Enabled && _configService.Current.AutoPlaySongOnTrackSelection && _glamourer.AutoReloadGearEnabled && _penumbra.APIAvailable;

    public static bool ScdFileStartsWithBpm(string gamePath)
    {
        var name = Path.GetFileName(gamePath.AsSpan());

        return name.StartsWith("bpm", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".scd", StringComparison.OrdinalIgnoreCase);
    }

    public bool HasActiveLocalCue(HashSet<string> moddedSounds)
    {
        lock (_gate)
        {
            return _localCues.Values.Any(cue => moddedSounds.Contains(cue.Path));
        }
    }

    public unsafe void RegisterPairOnFramework(Guid collection, Pair owner, IGameObject actor, Dictionary<string, string>? paths, HashSet<string>? songSwaps)
    {
        _dalamudUtil.EnsureIsOnFramework();
        lock (_gate)
        {
            if (!_ready || paths == null || !owner.IsVisible)
            {
                RemovePairOnFramework(collection);

                return;
            }

            _pairs.TryGetValue(collection, out var pair);
            if (pair != null && (pair.Owner != owner || pair.Actor != actor.Address || pair.Index != actor.ObjectIndex || pair.ObjectId != actor.GameObjectId))
            {
                RemovePairOnFramework(collection);
                pair = null;
            }

            if (pair == null)
            {
                pair = new(collection, owner, actor, paths);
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

                if (_logger.IsEnabled(LogLevel.Trace)) // Collect registered song paths only for the trace
                {
                    var songs = paths.Select(entry => $"{entry.Key} -> {entry.Value}");
                    _logger.LogTrace("[MUSIC] Registered actor: {actor:X} collection: {collection} songs: {paths}", actor.Address, collection, string.Join(", ", songs));
                }

                return;
            }

            pair.Paths = paths;
            foreach (var cue in _emitters.Values)
            {
                if (cue.Pair != pair || (cue.IsBpm && pair.Current != cue))
                {
                    continue;
                }

                if (!paths.ContainsKey(cue.Path))
                {
                    RemoveCue(cue, stopPlayback: true);
                    continue;
                }

                if (songSwaps?.Contains(cue.Path) != true)
                {
                    continue;
                }

                // A live emitter can outlast its sound. Only replace a playing, loading or already queued track
                var clip = ((SoundEmitter*)cue.Emitter)->Clip;
                if (clip == null ? !cue.Pending : !clip->IsPlaying() && !clip->GetIsLoadingSoundResource())
                {
                    continue;
                }

                _logger.LogTrace("[MUSIC] Swapping actor: {actor:X} path: {path}", pair.Actor, cue.Path);
                ScheduleCuePlayback(cue);
                StopEmitterClip(cue.Emitter);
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

            _pairsByActor.Remove(pair.Actor);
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
                if (!pair.Paths.TryGetValue(path, out var previous) || !incomingFileMappings.TryGetValue(path, out var target) || !Path.IsPathFullyQualified(target) || swaps?.Contains(path) == true)
                {
                    continue;
                }

                // Only a selected DJ can swap a non BPM sound we have observed
                if (!ScdFileStartsWithBpm(path) && (pair.Owner != _pairManager.Value.ActiveDj
                    || !_emitters.Values.Any(cue => cue.Pair == pair && string.Equals(cue.Path, path, StringComparison.OrdinalIgnoreCase))))
                {
                    continue;
                }

                swaps ??= new(StringComparer.OrdinalIgnoreCase);
                swaps.Add(path);
                if (swaps.Count == changes.Count)
                {
                    break;
                }

                // Multiple SCD paths can share one recording. Both sides of the change must match
                foreach (var (alias, source) in pair.Paths)
                {
                    if (string.Equals(previous, source, StringComparison.OrdinalIgnoreCase) && changes.Contains(alias)
                        && string.Equals(target, incomingFileMappings.GetValueOrDefault(alias), StringComparison.OrdinalIgnoreCase))
                    {
                        swaps.Add(alias);
                    }
                }
            }

            if (swaps != null)
            {
                changes.ExceptWith(swaps);
                _logger.LogTrace("[MUSIC] Replaced song mappings: {removed} actor: {actor:X} remaining changes: {remaining}", swaps.Count, pair.Actor, changes.Count);
            }

            return swaps;
        }
    }

    private void OnTrackSelection()
    {
        if (!AutoPlayLocalSong)
        {
            return;
        }

        lock (_gate)
        {
            if (_localCues.Count > 0)
            {
                _ = _framework.RunOnTick(RefreshLocalSongs, delayTicks: 1);
            }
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
                    if (_localCues.GetValueOrDefault(cue.Emitter) != cue)
                    {
                        continue;
                    }

                    // Only replace a playing modded sound whose physical file changed
                    var emitter = (SoundEmitter*)cue.Emitter;
                    var clip = emitter->Clip;
                    if (clip == null || !clip->IsPlaying() || clip->SoundResourceHandle == null)
                    {
                        continue;
                    }

                    var previous = System.Text.Encoding.UTF8.GetString(clip->SoundResourceHandle->FileName.AsSpan());
                    if (!Path.IsPathFullyQualified(previous) || string.Equals(Path.GetFullPath(previous), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    _logger.LogTrace("[MUSIC] Local selection path: {path} previous: {previous} file: {file}", cue.Path, previous, file);
                    ScheduleCuePlayback(cue);
                    StopEmitterClip(cue.Emitter);
                }
            }
            catch (Exception ex)
            {
                _logger.LogTrace(ex, "[MUSIC] Could not check local track path: {path}", cue.Path);
            }
        }
    }

    private unsafe void ScheduleCuePlayback(Cue cue)
    {
        cue.Pending = true;
        ((SoundEmitter*)cue.Emitter)->PlayTime = -1;
        int revision = ++cue.Revision;
        _ = _framework.RunOnTick(() => ResumeCueOnFramework(cue, revision), delayTicks: 3);
    }

    private bool IsCueCurrent(Cue cue, int revision)
    {
        if (!_ready || cue.Revision != revision)
        {
            return false;
        }

        if (cue.Pair == null)
        {
            return _localCues.GetValueOrDefault(cue.Emitter) == cue;
        }

        return _emitters.GetValueOrDefault(cue.Emitter) == cue && (!cue.IsBpm || cue == cue.Pair.Current);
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
                _logger.LogTrace("[MUSIC] Rearmed local AVFX sound path: {path}", cue.Path);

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
            // The emitter can be destroyed while checking the collection
            if (!IsCueCurrent(cue, revision))
            {
                return;
            }

            if (valid)
            {
                ResumeSongPlayback(cue);
            }
            else
            {
                RemovePairOnFramework(pair.Collection, resumeNativePlayback: true);
            }

            _logger.LogTrace("[MUSIC] Rearmed AVFX sound actor: {actor:X} path: {path} tracking: {tracking}", pair.Actor, cue.Path, valid);
        }
    }
}