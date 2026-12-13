using MareSynchronos.API.Data.Enum;
using MareSynchronos.Interop;
using MareSynchronos.MareConfiguration;
using MareSynchronos.PlayerData.Data;
using MareSynchronos.PlayerData.Factories;
using MareSynchronos.PlayerData.Handlers;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.PlayerData.Services;

public sealed class CacheCreationService : DisposableMediatorSubscriberBase
{
    private readonly PlayerDataFactory _characterDataFactory;
    private readonly MareConfigService _configService;
    private readonly CharacterData _playerData = new();

    private readonly ExperimentalMusic _music;
    private volatile HashSet<string> _moddedSounds = [];
    private int _requestedCacheKinds;
    private int _debouncedCacheKinds;
    private long _cacheDueAt;
    private Task _cacheCreationTask = Task.CompletedTask;
    private readonly SemaphoreSlim _playerChangesLock = new(1);
    private readonly HashSet<ObjectKind> _cachesToCreate = [];
    private readonly HashSet<ObjectKind> _currentlyCreating = [];
    private readonly HashSet<PlayerChanges> _debouncedPlayerChanges = [];
    private readonly HashSet<PlayerChanges> _queuedPlayerChanges = [];
    private readonly HashSet<PlayerChanges> _currentlyProcessingPlayerChanges = [];
    private readonly Dictionary<ObjectKind, GameObjectHandler> _playerRelatedObjects = [];
    private readonly CancellationTokenSource _runtimeCts = new();
    private readonly Queue<PlayerChanges> _playerChangesToUpdate = [];

    private CancellationTokenSource _creationCts = new();
    private CancellationTokenSource _playerChangesCts = new();
    private CancellationTokenSource _playerChangesDebounceCts = new();
    private bool _haltCharaDataCreation;
    private bool _isZoning = false;

    public CacheCreationService(ILogger<CacheCreationService> logger, MareMediator mediator, GameObjectHandlerFactory gameObjectHandlerFactory,
        PlayerDataFactory characterDataFactory, DalamudUtilService dalamudUtil, MareConfigService configService, ExperimentalMusic music) : base(logger, mediator)
    {
        _characterDataFactory = characterDataFactory;
        _configService = configService;
        _music = music;
        _playerRelatedObjects[ObjectKind.Player] = gameObjectHandlerFactory.Create(ObjectKind.Player, dalamudUtil.GetPlayerPtr, isOwnObject: true)
            .GetAwaiter().GetResult();
        _playerRelatedObjects[ObjectKind.MinionOrMount] = gameObjectHandlerFactory.Create(ObjectKind.MinionOrMount, () => dalamudUtil.GetMinionOrMountPtrFromFramework(), isOwnObject: true)
            .GetAwaiter().GetResult();
        _playerRelatedObjects[ObjectKind.Pet] = gameObjectHandlerFactory.Create(ObjectKind.Pet, () => dalamudUtil.GetPetPtrFromFramework(), isOwnObject: true)
            .GetAwaiter().GetResult();
        _playerRelatedObjects[ObjectKind.Companion] = gameObjectHandlerFactory.Create(ObjectKind.Companion, () => dalamudUtil.GetCompanionPtrFromFramework(), isOwnObject: true)
            .GetAwaiter().GetResult();

        Mediator.Subscribe<ZoneSwitchStartMessage>(this, (msg) => _isZoning = true);
        Mediator.Subscribe<ZoneSwitchEndMessage>(this, (msg) => _isZoning = false);

        Mediator.Subscribe<HaltCharaDataCreation>(this, (msg) =>
        {
            _haltCharaDataCreation = !msg.Resume;
        });

        Mediator.Subscribe<CreateCacheForObjectMessage>(this, (msg) =>
        {
            Logger.LogTrace("[REDRAW] sender Received CreateCacheForObject for {handler}, updating", msg.ObjectToCreateFor);
            AddCacheToCreate(msg.ObjectToCreateFor.ObjectKind);
        });

        Mediator.Subscribe<CreateCacheForEverythingMessage>(this, (msg) =>
        {
            Logger.LogTrace("[REDRAW] sender CreateCacheForEverything");
            AddCacheToCreate(ObjectKind.Player);
            AddCacheToCreate(ObjectKind.Pet);
            AddCacheToCreate(ObjectKind.MinionOrMount);
            AddCacheToCreate(ObjectKind.Companion);
        });

        Mediator.Subscribe<ClassJobChangedMessage>(this, (msg) =>
        {
            if (msg.GameObjectHandler == _playerRelatedObjects[ObjectKind.Player])
            {
                AddCacheToCreate(ObjectKind.Player);
                AddCacheToCreate(ObjectKind.Pet);
            }
        });

        Mediator.Subscribe<ClearCacheForObjectMessage>(this, (msg) =>
        {
            if (msg.ObjectToCreateFor.ObjectKind == ObjectKind.Pet)
            {
                Logger.LogTrace("Received clear cache for {obj}, ignoring", msg.ObjectToCreateFor);

                return;
            }
            Logger.LogDebug("Clearing cache for {obj}", msg.ObjectToCreateFor);
            AddCacheToCreate(msg.ObjectToCreateFor.ObjectKind);
        });

        // Penumbra
        Mediator.Subscribe<PenumbraModSettingChangedMessage>(this, (msg) =>
        {
            Logger.LogTrace("[REDRAW] sender Received Penumbra Mod settings change, updating everything");
            AddCacheToCreate(ObjectKind.Player);
            AddCacheToCreate(ObjectKind.Pet);
            AddCacheToCreate(ObjectKind.MinionOrMount);
            AddCacheToCreate(ObjectKind.Companion);
        });

        Mediator.Subscribe<PenumbraModOptionChangedMessage>(this, _ =>
        {
            var sounds = _moddedSounds;
            if (_configService.Current.UseExperimentalAudio && _configService.Current.UseExperimentalRedrawHandler
                && (sounds.Any(ExperimentalMusic.ScdFileStartsWithBpm) || _music.HasActiveLocalCue(sounds)))
            {
                AddCacheToCreate(ObjectKind.Player);
            }
        });

        // Glamourer
        Mediator.Subscribe<GlamourerChangedMessage>(this, (msg) =>
        {
            if (_isZoning) return;
            var changedType = msg.ObjectKind;
            if (changedType != null)
            {
                Logger.LogTrace("[REDRAW] sender Received GlamourerChangedMessage for {kind}", changedType);
                AddCacheToCreate(changedType.Value);
            }
        });

        // Customize+
        Mediator.Subscribe<CustomizePlusMessage>(this, (msg) =>
        {
            if (_isZoning) return;
            foreach (var item in _playerRelatedObjects.Keys.Where(kind => msg.All || kind == msg.ObjectKind))
            {
                Logger.LogDebug("Received CustomizePlus change, updating {obj}", item);
                AddCacheToCreate(item);
            }
        });

        // Heels
        Mediator.Subscribe<HeelsOffsetMessage>(this, (msg) =>
        {
            if (_isZoning)
            {
                return;
            }

            Logger.LogDebug("Received Heels Offset change, updating player changes");
            AddPlayerAddonPluginChangesToUpdate(PlayerChanges.Heels);
        });

        // Honorific
        Mediator.Subscribe<HonorificMessage>(this, (msg) =>
        {
            if (_isZoning)
            {
                return;
            }

            Logger.LogTrace("Current Honorific title: {old}  Changed title: {new}", _playerData.HonorificData, msg.NewHonorificTitle);
            if (!string.Equals(msg.NewHonorificTitle, _playerData.HonorificData, StringComparison.Ordinal))
            {
                Logger.LogDebug("Received Honorific change, updating player changes");
                AddPlayerAddonPluginChangesToUpdate(PlayerChanges.Honorific);
            }
        });

        // Pet Names
        Mediator.Subscribe<PetNamesMessage>(this, (msg) =>
        {
            if (_isZoning)
            {
                return;
            }

            if (!string.Equals(msg.PetNicknamesData, _playerData.PetNamesData, StringComparison.Ordinal))
            {
                Logger.LogDebug("Received Pet Nicknames change, updating player changes");
                AddPlayerAddonPluginChangesToUpdate(PlayerChanges.PetNames);
            }
        });

        // Moodles
        Mediator.Subscribe<MoodlesMessage>(this, (msg) =>
        {
            if (_isZoning)
            {
                return;
            }

            var changedType = msg.ObjectKind;
            if (changedType == ObjectKind.Player)
            {
                Logger.LogDebug("Received Moodles change, updating player changes");
                AddPlayerAddonPluginChangesToUpdate(PlayerChanges.Moodles);
            }
        });

        // Loci
        Mediator.Subscribe<LociUpdateMessage>(this, (msg) =>
        {
            if (_isZoning)
            {
                return;
            }

            var changedType = msg.ObjectKind;
            if (changedType != null)
            {
                Logger.LogDebug("Received Loci change for {kind}", changedType);
                AddCacheToCreate(changedType.Value);
            }
        });

        Mediator.Subscribe<FrameworkUpdateMessage>(this, (msg) =>
        {
            ProcessCacheCreation();
            ProcessAddonPluginChanges();
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        _playerRelatedObjects.Values.ToList().ForEach(p => p.Dispose());
        _runtimeCts.Cancel();
        _runtimeCts.Dispose();
        _creationCts.Cancel();
        _creationCts.Dispose();

        _playerChangesCts.Cancel();
        _playerChangesCts.Dispose();
        _playerChangesDebounceCts.Cancel();
        _playerChangesDebounceCts.Dispose();
        _playerChangesLock.Dispose();
    }

    private void AddCacheToCreate(ObjectKind kind = ObjectKind.Player)
    {
        // Producers can be on the framework or mediator thread. Only the framework drains requests
        Interlocked.Or(ref _requestedCacheKinds, 1 << (int)kind);
    }

    private void ProcessCacheCreation()
    {
        var requested = Interlocked.Exchange(ref _requestedCacheKinds, 0);
        if (requested != 0)
        {
            _debouncedCacheKinds |= requested;
            _cacheDueAt = Environment.TickCount64 + 1000;
        }

        if (_debouncedCacheKinds != 0 && Environment.TickCount64 >= _cacheDueAt)
        {
            foreach (var kind in _playerRelatedObjects.Keys)
            {
                if ((_debouncedCacheKinds & (1 << (int)kind)) != 0)
                {
                    _cachesToCreate.Add(kind);
                }
            }

            _debouncedCacheKinds = 0;
        }

        if (_isZoning || _haltCharaDataCreation) return;

        if (_cachesToCreate.Count == 0) return;

        if (_playerRelatedObjects.Any(p => p.Value.CurrentDrawCondition is not (DrawCondition.None or DrawCondition.DrawObjectZero or DrawCondition.ObjectZero)))
        {
            Logger.LogDebug("Waiting for draw to finish before executing cache creation");

            return;
        }

        if (!_cacheCreationTask.IsCompleted)
        {
            if (!_creationCts.IsCancellationRequested)
            {
                _cacheCreationTask = Task.WhenAll(_cacheCreationTask, _creationCts.CancelAsync());
            }

            return;
        }

        _creationCts.Dispose();
        _creationCts = new();
        var creationToken = _creationCts.Token;
        var runtimeToken = _runtimeCts.Token;
        _currentlyCreating.UnionWith(_cachesToCreate);
        _cachesToCreate.Clear();

        _cacheCreationTask = Task.Run(async () =>
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(creationToken, runtimeToken);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), linkedCts.Token).ConfigureAwait(false);
                if (Logger.IsEnabled(LogLevel.Trace)) // Avoid joining the object kinds being cached
                {
                    Logger.LogTrace("[REDRAW] sender Creating Caches for {objectKinds}", string.Join(", ", _currentlyCreating));
                }

                Dictionary<ObjectKind, CharacterDataFragment?> createdData = [];
                foreach (var objectKind in _currentlyCreating)
                {
                    createdData[objectKind] = await _characterDataFactory.BuildCharacterData(_playerRelatedObjects[objectKind], linkedCts.Token).ConfigureAwait(false);
                }

                // Keep metadata decompression, comparison and snapshot hashing off the framework callback
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                linkedCts.Token.ThrowIfCancellationRequested();
                foreach (var kvp in createdData)
                {
                    if (_configService.Current.UseExperimentalRedrawHandler && kvp.Value is CharacterDataFragmentPlayer player && player.ManipulationString != _playerData.ManipulationString
                        && PenumbraMetadata.AreEquivalent(_playerData.ManipulationString, player.ManipulationString))
                    {
                        // Keep the previous wire representation before computing the snapshot hash for all recipients
                        player.ManipulationString = _playerData.ManipulationString;
                        Logger.LogTrace("[REDRAW] sender retained equivalent metadata; record ordering or compression changed");
                    }

                    if (kvp.Key == ObjectKind.Player)
                    {
                        _moddedSounds = kvp.Value?.FileReplacements.Where(file => file.HasFileReplacement).SelectMany(file => file.GamePaths)
                            .Where(path => path.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
                    }

                    _playerData.SetFragment(kvp.Key, kvp.Value);
                }

                Mediator.Publish(new CharacterDataCreatedMessage(_playerData.ToAPI()));
                _currentlyCreating.Clear();
            }
            catch (OperationCanceledException)
            {
                Logger.LogTrace("[REDRAW] sender Cache Creation cancelled");
            }
            catch (Exception ex)
            {
                Logger.LogCritical(ex, "Error during Cache Creation Processing");
            }
            finally
            {
                Logger.LogDebug("Cache Creation complete");
            }
        });
    }

    private void AddPlayerAddonPluginChangesToUpdate(PlayerChanges playerChanges)
    {
        _playerChangesDebounceCts.Cancel();
        _playerChangesDebounceCts.Dispose();
        _playerChangesDebounceCts = new();

        var token = _playerChangesDebounceCts.Token;

        _playerChangesLock.Wait();
        try
        {
            _debouncedPlayerChanges.Add(playerChanges); // use hashset to dedupe PlayerChanges
        }
        finally
        {
            _playerChangesLock.Release();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), token).ConfigureAwait(false); // if this is too low, set higher, but updates take longer to propogate

                await _playerChangesLock.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    Logger.LogTrace("Player change debounce complete, queueing changes: {changes}", string.Join(", ", _debouncedPlayerChanges));

                    foreach (var item in _debouncedPlayerChanges)
                    {
                        if (_queuedPlayerChanges.Add(item))
                        {
                            _playerChangesToUpdate.Enqueue(item);
                        }
                    }

                    _debouncedPlayerChanges.Clear();
                }
                finally
                {
                    _playerChangesLock.Release();
                }
            }
            catch (OperationCanceledException)
            {
                Logger.LogTrace("Player change debounce cancelled");
            }
            catch (Exception ex)
            {
                Logger.LogCritical(ex, "Error during player change debounce processing");
            }
        });
    }

    private void ProcessAddonPluginChanges()
    {
        if (_isZoning || _haltCharaDataCreation) return;

        if (!HasPendingPlayerChanges()) return;

        bool fullPlayerUpdateQueued = false;

        if (((_debouncedCacheKinds | Volatile.Read(ref _requestedCacheKinds)) & (1 << (int)ObjectKind.Player)) != 0) // our changes will get picked up by the full update
        {
            Logger.LogDebug("Object Cache already contains ObjectKind.Player, skipping update.");
            // If an addon plugin is ever not fully updated when ObjectKind == Player, this will need to be updated.
            fullPlayerUpdateQueued = true;
        }

        if (_playerRelatedObjects.Any(p => p.Value.CurrentDrawCondition is not (DrawCondition.None or DrawCondition.DrawObjectZero or DrawCondition.ObjectZero)))
        {
            Logger.LogDebug("Waiting for draw to finish before processing player changes");
            return;
        }

        if (!_playerChangesLock.Wait(0))
        {
            return;
        }

        var previous = _playerChangesCts;
        _playerChangesCts = new();
        var processingToken = _playerChangesCts.Token;
        _ = previous.CancelAsync().ContinueWith(_ => previous.Dispose(), TaskScheduler.Default);
        var playerChangesToProcess = new List<PlayerChanges>();
        try
        {
            while (_playerChangesToUpdate.TryDequeue(out var playerChange))
            {
                _queuedPlayerChanges.Remove(playerChange);

                if (fullPlayerUpdateQueued) continue;

                if (_currentlyProcessingPlayerChanges.Add(playerChange))
                {
                    playerChangesToProcess.Add(playerChange);
                }
            }
        }
        finally
        {
            _playerChangesLock.Release();
        }

        if (playerChangesToProcess.Count == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(processingToken, _runtimeCts.Token);

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), linkedCts.Token).ConfigureAwait(false); // if this is too low, set higher, but updates take longer to propogate

                if (Logger.IsEnabled(LogLevel.Trace)) // Avoid joining the pending player changes
                {
                    Logger.LogTrace("[REDRAW] sender Processing player changes: {changes}", string.Join(", ", playerChangesToProcess));
                }

                foreach (var change in playerChangesToProcess)
                {
                    linkedCts.Token.ThrowIfCancellationRequested();

                    var data = await _characterDataFactory.GetAddonPluginPlayerData(change).ConfigureAwait(false);

                    _playerData.SetAddonPluginPlayerData(change, data); // update our own local data for each type so we can detect future changes

                    Mediator.Publish(new AddonPluginChangesCreatedMessage(change, data)); // this could be aggregated with a list of plugins so we only send 1 update
                }
            }
            catch (OperationCanceledException)
            {
                Logger.LogDebug("Player change processing cancelled");
            }
            catch (Exception ex)
            {
                Logger.LogCritical(ex, "Error during player change processing");
            }
            finally
            {
                await _playerChangesLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);

                try
                {
                    foreach (var playerChange in playerChangesToProcess)
                    {
                        _currentlyProcessingPlayerChanges.Remove(playerChange);
                    }
                }
                finally
                {
                    _playerChangesLock.Release();
                }

                Logger.LogDebug("Player change processing complete");
            }
        });
    }

    private bool HasPendingPlayerChanges()
    {
        if (!_playerChangesLock.Wait(0))
        {
            return false;
        }

        try
        {
            return _playerChangesToUpdate.Count != 0;
        }
        finally
        {
            _playerChangesLock.Release();
        }
    }
}