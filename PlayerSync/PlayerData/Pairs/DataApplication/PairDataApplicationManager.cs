using Dalamud.Plugin.Services;
﻿using MareSynchronos.API.Data.Enum;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.API.Dto.User;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.MareConfiguration;
using MareSynchronos.Services;
using MareSynchronos.Services.Events;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.Configuration;
using MareSynchronos.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PlayerSync.Api;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace MareSynchronos.PlayerData.Pairs;

public sealed partial class PairDataApplicationManager : DisposableMediatorSubscriberBase
{
    private sealed record CharacterDataApplication(OnlineUserCharaDataDto Dto, long DataApplicationSequence);

    private readonly MareConfigService _configurationService;
    private readonly PlayerPerformanceConfigService _performanceConfig;
    private readonly PerformanceConfigurationManager _performanceConfigurationManager;
    private readonly PlayerPerformanceService _playerPerformanceService;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly PairManager _pairManager;
    private readonly CancellationToken _applicationStopping;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly IpcManager _ipcManager;

    private readonly object _applyDataLock = new();
    private readonly List<Pair> _applyDataQueue = [];
    private readonly ConcurrentDictionary<Pair, CharacterDataApplication> _applyQueuedDataQueue = [];
    private readonly object _deferredApplicationLock = new();
    private readonly ConcurrentDictionary<Pair, CharacterDataApplication> _deferredPairDataApplications = [];
    private readonly HashSet<Pair> _runningApplyDataTasks = [];
    private readonly Dictionary<Pair, (bool Force, bool Filter, AppearanceLoadMode LoadMode)> _pendingAppearanceReapplies = [];

    private CancellationTokenSource? _dataApplicationPipelineTopLevelCts = new();
    private readonly Task _dataApplicationManagerTask;
    private readonly Task _pendingDeferredTask;
    private int _maxConcurrentApplyData;

    private long _dataApplicationSequence = 0;
    private bool _isZoning = false;
    private bool _isConnected = false;
    private bool _isPlayerIdle = false;

    public PairDataApplicationManager(ILogger<PairDataApplicationManager> logger, DalamudUtilService dalamudUtilService, IpcManager ipcManager,
                MareConfigService configurationService, ServerConfigurationManager serverConfigurationManager, MareMediator mediator, PairManager pairManager,
                PlayerPerformanceConfigService performanceConfig, PerformanceConfigurationManager performanceConfigurationManager, PlayerPerformanceService playerPerformanceService, IFramework framework,
                IHostApplicationLifetime lifetime)
        : base(logger, mediator)
    {
        _framework = framework;
        _applicationStopping = lifetime.ApplicationStopping;
        _configurationService = configurationService;
        _performanceConfig = performanceConfig;
        _performanceConfigurationManager = performanceConfigurationManager;
        _playerPerformanceService = playerPerformanceService;
        _serverConfigurationManager = serverConfigurationManager;
        _dalamudUtilService = dalamudUtilService;
        _ipcManager = ipcManager;
        _pairManager = pairManager;
        _maxConcurrentApplyData = _configurationService.Current.MaxConcurrentApplications < 1 ? 1 : _configurationService.Current.MaxConcurrentApplications;

        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => UpdatePendingPairRevertsOnFramework());
        Mediator.Subscribe<AdaptiveVisibilityChangedMessage>(this, _ => RefreshAdaptiveVisibility());
        Mediator.Subscribe<ReapplyCachedPairDataMessage>(this, (msg) =>
        {
            if (msg.LoadMode != AppearanceLoadMode.Normal || msg.DoAppearanceChecking || IsAdaptiveVisibilityEnabled)
            {
                QueueAppearanceReapply(msg.Pair, msg.ForceApplyMods, loadMode: msg.LoadMode);
            }
            else
            {
                _ = _pairManager.RunPairWorkAsync(() => ReapplyCachedPairData(msg.Pair, msg.ForceApplyMods));
            }
        });
        Mediator.Subscribe<DisconnectedMessage>(this, (_) =>
        {
            _isConnected = false;
            if (IsStopping)
            {
                return;
            }

            CancelDataApplications();
            ClearDataApplicationQueues();
        });
        Mediator.Subscribe<ZoneSwitchStartMessage>(this, (_) =>
        {
            _isZoning = true;
            CancelDataApplications();
            ClearDataApplicationQueues(clearAppearanceReapplies: false);
        });
        Mediator.Subscribe<DalamudLogoutMessage>(this, (_) =>
        {
            _isZoning = true;
            CancelDataApplications();
            ClearDataApplicationQueues();
        });
        Mediator.Subscribe<DalamudLoginMessage>(this, (_) =>
        {
            _isZoning = false;
            _isPlayerIdle = false;
        });
        Mediator.Subscribe<PairOfflineMessage>(this, (msg) =>
        {
            _deferredPairDataApplications.TryRemove(msg.Pair, out _);
            lock (_applyDataLock)
            {
                _pendingAppearanceReapplies.Remove(msg.Pair);
                _loadedPairs.Remove(msg.Pair);
            }
        });
        Mediator.Subscribe<ConnectedMessage>(this, (_) => _isConnected = !IsStopping);
        Mediator.Subscribe<ZoneSwitchEndMessage>(this, (_) => _isZoning = false);
        Mediator.Subscribe<PlayerIdleStartMessage>(this, _ => _isPlayerIdle = true);
        Mediator.Subscribe<PlayerIdleEndMessage>(this, _ => _isPlayerIdle = false);

        _pendingDeferredTask = CheckForDeferredPairDataApplication(_applicationStopping);
        _dataApplicationManagerTask = ProcessApplyDataQueue(_applicationStopping);

        _applicationStopping.Register(StopPairApplications);
        Logger.LogTrace("{class} created.", nameof(PairDataApplicationManager));
    }

    public Task RunPairActionOnFrameworkThread(Action action) => _pairManager.RunPairWorkAsync(() => _dalamudUtilService.RunOnFrameworkThread(action, _applicationStopping));

    private CancellationToken PipelineToken
    {
        get
        {
            lock (_applyDataLock)
            {
                return _dataApplicationPipelineTopLevelCts?.Token ?? new CancellationToken(canceled: true);
            }
        }
    }

    private void CancelDataApplications()
    {
        CancellationTokenSource? previous;
        lock (_applyDataLock)
        {
            previous = _dataApplicationPipelineTopLevelCts;
            _dataApplicationPipelineTopLevelCts = IsStopping ? null : new();
        }

        previous.CancelDispose();
    }

    public int MaxConcurrentApplyData
    {
        get
        {
            lock (_applyDataLock)
            {
                return _maxConcurrentApplyData;
            }
        }
        set
        {
            lock (_applyDataLock)
            {
                var max = value;
                if (max < 1)
                {
                    max = 1;
                }
                _maxConcurrentApplyData = max;
                _configurationService.Current.MaxConcurrentApplications = max;
                _configurationService.Save();
            }
        }
    }
    private bool IsDeferredDueToCombatOrPerforming => (_configurationService.Current.AutoPauseDataApplicationWhenPerforming
        && _dalamudUtilService.IsPerforming) || _dalamudUtilService.IsInCombat;
    private string? DeferralReason => IsDeferredDueToCombatOrPerforming ? "during combat or a performance"
        : _isPlayerIdle ? "until you return"
        : _dalamudUtilService.IsInCutscene || _dalamudUtilService.IsOccupiedInCutSceneEvent || _dalamudUtilService.IsInGpose ? "during GPose or a cutscene"
        : !_ipcManager.Penumbra.APIAvailable || !_ipcManager.Glamourer.APIAvailable ? "until Penumbra and Glamourer are available"
        : null;
    private bool DeferringDataApplications => DeferralReason != null;

    public void ProcessIncommingCharacterDataDto(OnlineUserCharaDataDto dto)
    {
        if (IsStopping)
        {
            return;
        }

        if (!_pairManager.TryGetPairByUserData(dto.User, out var pair) || pair == null)
        {
            throw new InvalidOperationException("No user found for " + dto.User);
        }

        var queuedData = new CharacterDataApplication(dto, Interlocked.Increment(ref _dataApplicationSequence));
        string received = dto.AddonPlugin.HasValue ? $"Received {dto.AddonPlugin} data." : "Received full character data.";
        pair.PublishEvent(nameof(PairManager), received, coalesce: dto.AddonPlugin.HasValue);

        if (!pair.CanApplyModdedData || DeferringDataApplications) // defer this pair for now
        {
            Logger.LogTrace("[REDRAW] Pair is not in a valid state or we are deferring data application: {pair} cachedPlayer: {cached} " +
                "isDeferred: {deferred} isVisible: {visible} modelReady: {ready} hasTaskRunning: {task}",
                pair.PairUIDName, pair.HasCachedPlayer, IsDeferredDueToCombatOrPerforming, pair.IsVisible, pair.IsModelReady, pair.HasDataApplicationTaskRunning);

            QueueOrRequeueDeferredData(pair, queuedData);
        }
        else
        {
            if (dto.AddonPlugin != null) // process the dto via the addon plugin path if AddonPlugin exists
            {
                Logger.LogTrace("Received partial character data for {pair} for plugin: {plugin}", pair.PairUIDName, dto.AddonPlugin);

                lock (_applyDataLock)
                {
                    // check if we have a pending Dto and update it so that the full update doesn't overwrite the latest state
                    if (_applyQueuedDataQueue.TryGetValue(pair, out var existingQueuedData))
                    {
                        UpdateExistingDtoAddonData(existingQueuedData.Dto, dto);
                    }
                }

                _ = _pairManager.RunPairWorkAsync(() => pair.ApplyAddonPluginUpdate(dto, PipelineToken));
            }
            else
            {
                AddApplyDataToQueue(pair, queuedData);
            }
        }
    }

    public bool HasNewerFullUpdate(Pair pair, long sequence)
    {
        if (_deferredPairDataApplications.TryGetValue(pair, out var deferred) && deferred.Dto.AddonPlugin == null && deferred.DataApplicationSequence > sequence)
        {
            return true;
        }

        return _applyQueuedDataQueue.TryGetValue(pair, out var queued) && queued.Dto.AddonPlugin == null && queued.DataApplicationSequence > sequence;
    }

    private void ClearDataApplicationQueues(bool clearAppearanceReapplies = true)
    {
        ResetAdaptiveVisibility();
        lock (_applyDataLock)
        {
            _applyDataQueue.Clear();
            _applyQueuedDataQueue.Clear();
            _runningApplyDataTasks.Clear();
            if (clearAppearanceReapplies)
            {
                _pendingAppearanceReapplies.Clear();
            }
            else
            {
                foreach (var pair in _pendingAppearanceReapplies.Where(entry => entry.Value.Filter).Select(entry => entry.Key).ToArray())
                {
                    _pendingAppearanceReapplies.Remove(pair);
                }
            }
        }

        lock (_deferredApplicationLock)
        {
            _deferredPairDataApplications.Clear();
        }
    }

    private async Task ReapplyCachedPairData(Pair pair, bool force = true)
    {
        var cancellationToken = PipelineToken;
        const int maxAttempts = 3;
        int attempts = 0;

        void ReportCachedApplicationFailure()
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                bool retrying = attempts < maxAttempts;
                string message = retrying ? "Cached character data application failed. PlayerSync will retry." : "Cached character data could not be applied.";
                pair.PublishEvent(nameof(PairDataApplicationManager), message, retrying ? EventSeverity.Warning : EventSeverity.Error, coalesce: true);
            }
        }

        while (attempts < maxAttempts && !cancellationToken.IsCancellationRequested) // chances are if this fails we're already on to a new dto from the pair
        {
            attempts++;

            bool hadErrors = false;
            bool started = false;
            bool completed = false;

            Guid applicationBase = Guid.NewGuid();
            Stopwatch stopwatch = Stopwatch.StartNew();
            try
            {
                if (pair.CachedPlayer == null || !_isConnected || !pair.IsVisible || !pair.HasCachedData)
                {
                    Logger.LogDebug("Cached data application stopped for {pair}", pair.PairUIDName);
                    return;
                }

                started = pair.TryStartFullDataApplication(applicationBase, false);
                if (!started)
                {
                    Logger.LogTrace("[BASE-{appBase}] Can't apply cached data application for {pair}, another application is already running!",
                        applicationBase, pair.PairUIDName);

                    break;
                }

                Logger.LogTrace("[BASE-{appBase}] Starting cached data application for {pair}", applicationBase, pair.PairUIDName);
                var appearanceFilter = pair.ShouldFilterMods ? AppearanceFilterReason.ModFiltering : AppearanceFilterReason.None;
                await pair.ApplyCachedDataAync(applicationBase, cancellationToken, force, appearanceFilter).ConfigureAwait(false);
                completed = true;

                break;
            }
            catch (OperationCanceledException)
            {
                if (IsStopping)
                {
                    return;
                }

                hadErrors = true;
                Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Cancelled, pair.PlayerName,
                        pair.UserData, nameof(ApplyPairDataAsync), EventSeverity.Warning, $"Cached data application was cancelled for {pair.PairUIDName}")));
            }
            catch (PairDataApplicationException ex)
            {
                hadErrors = true;
                if (ex.Reason != PairDataExceptionReason.ThresholdViolation)
                {
                    ReportCachedApplicationFailure();
                }

                Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Failed, pair.PlayerName,
                        pair.UserData, nameof(ApplyPairDataAsync), EventSeverity.Error, $"Cached data application failed for {pair.PairUIDName}, {ex.Reason}")));

                if (ex.Reason != PairDataExceptionReason.InvalidCharacterState)
                {
                    Logger.LogWarning("[BASE-{appBase}] An error occured during cached data application for {pair}: {reason} - {msg}",
                        applicationBase, pair.PairUIDName, ex.Reason, ex.Message);
                }

                continue;
            }
            catch (Exception ex)
            {
                hadErrors = true;
                ReportCachedApplicationFailure();
                Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Failed, pair.PlayerName,
                        pair.UserData, nameof(ApplyPairDataAsync), EventSeverity.Error, $"Cached data application failed for {pair.PairUIDName}, {ex.Message}")));

                Logger.LogError(ex, "[BASE-{appBase}] An error occured during cached data application for {pair}", applicationBase, pair.PairUIDName);
            }
            finally
            {
                stopwatch.Stop();
                if (started)
                {
                    AdaptiveAppearanceApplicationEnd(pair);
                    pair.EndDataApplication(applicationBase);
                }

                if (completed && !hadErrors)
                {
                    Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Completed, pair.PlayerName, pair.UserData,
                        nameof(ApplyPairDataAsync), EventSeverity.Informational,
                        $"Cached data application task for {pair.PairUIDName} completed in {stopwatch.ElapsedMilliseconds}ms")));
                }
            }
        }
    }

    private void QueueAppearanceReapply(Pair pair, bool force = false, bool filterAppearance = false, AppearanceLoadMode loadMode = AppearanceLoadMode.Normal)
    {
        lock (_applyDataLock)
        {
            if (!IsStopping && _isConnected && pair.IsOnline && (pair.HasCachedData || loadMode != AppearanceLoadMode.Normal))
            {
                var pending = _pendingAppearanceReapplies.GetValueOrDefault(pair);
                if (loadMode == AppearanceLoadMode.Normal)
                {
                    loadMode = pending.LoadMode;
                }

                _pendingAppearanceReapplies[pair] = (force || pending.Force || loadMode != AppearanceLoadMode.Normal, filterAppearance || pending.Filter, loadMode);
            }
        }
    }

    private void QueueOrRequeueDeferredData(Pair pair, CharacterDataApplication? incomingQueuedData, bool force = false, bool filterAppearance = false,
        AppearanceLoadMode loadMode = AppearanceLoadMode.Normal)
    {
        if (incomingQueuedData == null || filterAppearance || loadMode != AppearanceLoadMode.Normal)
        {
            QueueAppearanceReapply(pair, force, filterAppearance, loadMode);
        }
        if (incomingQueuedData == null)
        {
            return;
        }
        lock (_deferredApplicationLock)
        {
            if (IsStopping)
            {
                return;
            }

            // handle requeue of data when data application is in progress
            // this is different than updating queued data since the data is no longer queued when in flight
            // important so that cached data during pair visibility changes doesn't overwrite newer incoming dtos
            bool isRunning;
            lock (_applyDataLock)
            {
                isRunning = _runningApplyDataTasks.Contains(pair);
            }
            if (isRunning)
            {
                // only would be true if requeued
                bool runningDataApplicationIsNewer = pair.PendingDataSequenceNumber > incomingQueuedData.DataApplicationSequence;

                // we requeued a full data application but the running one is already newer
                // note that we don't requeue partial data applications, this is more of a safety check
                if (runningDataApplicationIsNewer && incomingQueuedData.Dto.AddonPlugin == null)
                {
                    return;
                }
            }

            if (!_deferredPairDataApplications.ContainsKey(pair))
            {
                string reason = DeferralReason ?? "until the player is available";
                pair.PublishEvent(nameof(PairManager), $"Character data application deferred {reason}.", coalesce: true);
            }

            // handles updating queued data as new dto come in
            _deferredPairDataApplications.AddOrUpdate(pair, incomingQueuedData, (_, existingQueuedData) =>
            {
                if (incomingQueuedData.DataApplicationSequence > existingQueuedData.DataApplicationSequence)
                {
                    if (incomingQueuedData.Dto.AddonPlugin == null)
                    {
                        return incomingQueuedData; // newer full update, so use this one
                    }

                    lock (_applyDataLock)
                    {
                        // Incoming is newer, but it's also just a partial, so update the existing dto
                        UpdateExistingDtoAddonData(existingQueuedData.Dto, incomingQueuedData.Dto);
                    }

                    return new CharacterDataApplication(existingQueuedData.Dto, incomingQueuedData.DataApplicationSequence);
                }
                if (existingQueuedData.Dto.AddonPlugin != null)
                {
                    lock (_applyDataLock)
                    {
                        UpdateExistingDtoAddonData(incomingQueuedData.Dto, existingQueuedData.Dto);
                    }

                    return incomingQueuedData;
                }

                return existingQueuedData;
            });
        }

        Mediator.Publish(new EventMessage(new DataApplicationEvent(Guid.Empty, DataApplicationStatus.Deferred, pair.PlayerName, pair.UserData,
            nameof(QueueOrRequeueDeferredData), EventSeverity.Informational, $"Queueing {pair.PairUIDName}.")));
    }

    private static void UpdateExistingDtoAddonData(OnlineUserCharaDataDto existingDto, OnlineUserCharaDataDto newDto)
    {
        if (newDto.AddonPlugin == AddonPlugin.Heels)
        {
            existingDto.CharaData.HeelsData = newDto.CharaData.HeelsData;
        }
        else if (newDto.AddonPlugin == AddonPlugin.Honorific)
        {
            existingDto.CharaData.HonorificData = newDto.CharaData.HonorificData;
        }
        else if (newDto.AddonPlugin == AddonPlugin.Moodles)
        {
            existingDto.CharaData.MoodlesData = newDto.CharaData.MoodlesData;
        }
        else if (newDto.AddonPlugin == AddonPlugin.Loci)
        {
            existingDto.CharaData.LociData = newDto.CharaData.LociData;
        }
        else if (newDto.AddonPlugin == AddonPlugin.PetNames)
        {
            existingDto.CharaData.PetNamesData = newDto.CharaData.PetNamesData;
        }
        else
        {
            throw new InvalidDataException("Got an unknown AddonPlugin type!");
        }
    }

    private bool HasTopLoadingPriority(Pair pair) => pair.IsDirectlyPaired || _pairManager.IsDj(pair);

    // enqueues a pair and dto, or updates the dto if the data application hasn't run yet for the pair
    private void AddApplyDataToQueue(Pair pair, CharacterDataApplication queuedData)
    {
        // we only use triangles for models we are aware of
        var triangles = IsAdaptiveVisibilityEnabled && _performanceConfig.Current.IncludeTriangleCountInAdaptiveVisibility ? _playerPerformanceService.GetCachedTriangleCount(queuedData.Dto.CharaData) : -1;
        lock (_applyDataLock)
        {
            if (IsStopping)
            {
                return;
            }

            if (!_applyQueuedDataQueue.TryGetValue(pair, out var existingQueuedData))
            {
                _applyDataQueue.Add(pair);
            }
            else if (existingQueuedData.DataApplicationSequence > queuedData.DataApplicationSequence)
            {
                return;
            }

            Volatile.Write(ref pair.AdaptiveTriangleCount, triangles);
            _applyQueuedDataQueue[pair] = queuedData;
        }
        Mediator.Publish(new EventMessage(new DataApplicationEvent(Guid.Empty, DataApplicationStatus.Queued, pair.PlayerName, pair.UserData,
            nameof(AddApplyDataToQueue), EventSeverity.Informational, $"Queueing data application for {pair.PairUIDName}.")));
    }

    // This runs through the queue and kicks off the data application task per queued pair entry
    private async Task ProcessApplyDataQueue(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                {
                    try
                    {
                        await UpdateAdaptiveVisibilityAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        SetAdaptivePruneCandidates(null);
                        Logger.LogWarning(ex, "[ADAPTIVE] Could not update pair visibility or device statistics!");
                    }

                    if (!_isConnected || _isZoning)
                    {
                        await Task.Delay(150, cancellationToken).ConfigureAwait(false);

                        continue;
                    }

                    foreach (var (pair, queuedData, force, filter, loadMode) in GetAvailableAndReadyDataApplications())
                    {
                        _ = _pairManager.RunPairWorkAsync(() => ApplyPairDataAsync(pair, queuedData, force, filter, loadMode, PipelineToken));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                //
            }
        }
    }

    private List<(Pair Pair, CharacterDataApplication? Data, bool Force, bool Filter, AppearanceLoadMode LoadMode)> GetAvailableAndReadyDataApplications()
    {
        List<(Pair, CharacterDataApplication?, bool, bool, AppearanceLoadMode)> applications = [];
        lock (_applyDataLock)
        {
            bool adaptive = IsAdaptiveVisibilityEnabled;
            bool deferring = DeferringDataApplications || _dalamudUtilService.IsSyncPausedByDuty || _dalamudUtilService.IsSyncPausedByPvP;
            foreach (var pair in _pendingAppearanceReapplies.Where(entry => !entry.Key.IsOnline || (!entry.Key.HasCachedData && entry.Value.LoadMode == AppearanceLoadMode.Normal))
                .Select(entry => entry.Key).ToArray())
            {
                _pendingAppearanceReapplies.Remove(pair);
            }

            if (_runningApplyDataTasks.Count >= _maxConcurrentApplyData || (_applyDataQueue.Count == 0 && _pendingAppearanceReapplies.Count == 0))
            {
                return applications;
            }

            var ready = _applyDataQueue.Concat(_pendingAppearanceReapplies.Keys).Distinct().Where(pair => !_runningApplyDataTasks.Contains(pair) 
                && ((!adaptive && _applyQueuedDataQueue.ContainsKey(pair)) 
                || (!deferring && pair.IsOnline && !pair.IsPaused 
                && !pair.UserPair.OtherPermissions.IsPaused() 
                && pair.CanApplyModdedData 
                && !_deferredPairDataApplications.ContainsKey(pair))));
            if (adaptive)
            {
                ready = OrderAdaptivePairs(ready).OrderByDescending(pair => _pendingAppearanceReapplies.GetValueOrDefault(pair).LoadMode != AppearanceLoadMode.Normal)
                    .ThenByDescending(pair => _pendingAppearanceReapplies.GetValueOrDefault(pair).Filter);
            }
            else
            {
                // DJ status can change while queued. Keep newest updates first for direct pairs and DJs, and FIFO for everyone else
                ready = ready.OrderByDescending(pair => HasTopLoadingPriority(pair) ? _applyQueuedDataQueue.GetValueOrDefault(pair)?.DataApplicationSequence ?? 0 : -1);
            }

            foreach (var pair in ready.ToArray())
            {
                if (_runningApplyDataTasks.Count >= _maxConcurrentApplyData)
                {
                    break;
                }

                bool hasDto = _applyQueuedDataQueue.TryGetValue(pair, out var data);
                var (force, filter, loadMode) = _pendingAppearanceReapplies.GetValueOrDefault(pair);
                if (!hasDto && !pair.HasCachedData)
                {
                    continue;
                }
                if (adaptive && !hasDto && !force && !filter && pair.IsFilteredByAdaptiveVisibility && !BypassAdaptiveFiltering(pair) && !CanLoadAdaptiveAppearance(pair, checkEstimatedBytes: true))
                {
                    continue;
                }

                _applyQueuedDataQueue.TryRemove(pair, out _);
                _applyDataQueue.Remove(pair);
                _pendingAppearanceReapplies.Remove(pair);
                _runningApplyDataTasks.Add(pair);
                applications.Add((pair, data, force, filter, loadMode));
            }
        }

        return applications;
    }

    // This handles running and awaiting the data application pipeline
    private async Task ApplyPairDataAsync(Pair pair, CharacterDataApplication? queuedData, bool force, bool filterAppearance, AppearanceLoadMode loadMode, CancellationToken cancellationToken)
    {
        Stopwatch? stopwatch = null;
        bool hadErrors = false;
        bool hasStarted = false;
        bool forceLoad = loadMode != AppearanceLoadMode.Normal;
        Guid applicationBase = Guid.NewGuid();

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (queuedData == null && (!pair.IsOnline || !pair.HasCachedData))
            {
                return;
            }

            if (!pair.CanApplyModdedData || DeferringDataApplications || ((queuedData == null || forceLoad) && (_isZoning || pair.IsPaused || pair.UserPair.OtherPermissions.IsPaused())))
            {
                QueueOrRequeueDeferredData(pair, queuedData, force, filterAppearance, loadMode);

                return;
            }

            if (!pair.TryStartFullDataApplication(applicationBase, false)) // this will set the gate if it returns true
            {
                throw new PairDataApplicationException(PairDataExceptionReason.ApplicationTaskRunning,
                    $"[BASE-{applicationBase}] Tried to start data application but another task is already running!");
            }

            stopwatch = Stopwatch.StartNew();
            hasStarted = true;

            Logger.LogDebug("[REDRAW] receiver start app: {app} uid: {uid} source: {source} sequence: {sequence} force: {force} loadMode: {loadMode}", applicationBase, pair.UserData.UID,
                queuedData == null ? "cached" : "dto", queuedData?.DataApplicationSequence, force, loadMode);
            // The entire pipeline chains a Task so we know when it's finished (or fails)
            // If a pair is no longer valid by the time it gets through the queue, the pipeline will throw and requeue the data application
            bool loadOnce = loadMode == AppearanceLoadMode.Once;
            bool filterMods = !loadOnce && pair.ShouldFilterMods;
            bool filtered = !loadOnce && !filterMods && await FilterAdaptiveAppearanceAsync(pair, queuedData?.Dto.CharaData, force, filterAppearance, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (loadMode == AppearanceLoadMode.WithOverrides && filtered)
            {
                if (_isConnected && !_isZoning && pair.IsVisible && _performanceConfigurationManager.ChangeOverride(PairOverrideList.PairVisibility, pair.UserData, add: true))
                {
                    RefreshAdaptiveVisibility();
                }

                filtered = false;
            }
            var appearanceFilter = filterMods ? AppearanceFilterReason.ModFiltering : AppearanceFilterReason.None;
            if (filtered)
            {
                appearanceFilter = AppearanceFilterReason.Adaptive;
            }

            if (queuedData == null)
            {
                await pair.ApplyCachedDataAync(applicationBase, cancellationToken, force, appearanceFilter, loadMode).ConfigureAwait(false);
            }
            else
            {
                await pair.ApplyDataAsync(applicationBase, queuedData.Dto, queuedData.DataApplicationSequence, cancellationToken, force, appearanceFilter, loadMode).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            hadErrors = true;
            if (IsStopping)
            {
                return;
            }

            if ((queuedData == null || forceLoad) && _isConnected)
            {
                QueueAppearanceReapply(pair, force, filterAppearance, loadMode);
            }

            Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Cancelled, pair.PlayerName,
                    pair.UserData, nameof(ApplyPairDataAsync), EventSeverity.Warning, $"Data application was cancelled for {pair.PairUIDName}")));

            Logger.LogDebug("[REDRAW] [BASE-{appBase}] Queued data application was cancelled for {pair}", applicationBase, pair.PairUIDName);
        }
        catch (PairDataApplicationException ex)
        {
            hadErrors = true;

            if (ex.Reason == PairDataExceptionReason.ThresholdViolation)
            {
                return;
            }

            if (!cancellationToken.IsCancellationRequested && _isConnected && (!_isZoning || queuedData == null))
            {
                if (ex.Reason == PairDataExceptionReason.IpcInvocationError)
                {
                    pair.PublishEvent(nameof(PairDataApplicationManager), "Character data application failed. PlayerSync will retry.", EventSeverity.Warning, coalesce: true);
                }

                Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Failed, pair.PlayerName,
                    pair.UserData, nameof(ApplyPairDataAsync), EventSeverity.Error, $"Requeueing failed data application for {pair.PairUIDName}, {ex.Reason}")));

                Logger.LogDebug("[REDRAW] [BASE-{appBase}] Requeueing failed data application for {pair} due to {reason}", applicationBase, pair.PairUIDName, ex.Reason);
                QueueOrRequeueDeferredData(pair, queuedData, force, filterAppearance, loadMode);
            }
        }
        catch (Exception ex)
        {
            hadErrors = true;

            pair.PublishEvent(nameof(PairDataApplicationManager), "Character data could not be applied.", EventSeverity.Error);
            Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Failed, pair.PlayerName,
                    pair.UserData, nameof(ApplyPairDataAsync), EventSeverity.Error, $"Data application failed for {pair.PairUIDName}, {ex.Message}")));

            Logger.LogError(ex, "[BASE-{appBase}] Failed to apply queued pair data for {pair}", applicationBase, pair.PairUIDName);
        }
        finally
        {
            if (hasStarted)
            {
                AdaptiveAppearanceApplicationEnd(pair);
                pair.EndDataApplication(applicationBase); // release the gate
                stopwatch?.Stop();
            }

            if (hasStarted && !IsStopping)
            {
                if (hadErrors)
                {
                    Logger.LogWarning("[BASE-{appBase}] Queued data application was cancelled or failed for {pair} after {elapsedMs}ms",
                        applicationBase, pair.PairUIDName, stopwatch!.ElapsedMilliseconds);
                }
                else
                {
                    Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Completed, pair.PlayerName, pair.UserData,
                        nameof(ApplyPairDataAsync), EventSeverity.Informational,
                        $"Data application task for {pair.PairUIDName} completed in {stopwatch!.ElapsedMilliseconds}ms")));

                    Logger.LogDebug("[REDRAW] [BASE-{appBase}] Queued data application finished for {pair} in {elapsedMs}ms", applicationBase, pair.PairUIDName, stopwatch!.ElapsedMilliseconds);
                }

                await Task.Delay(20 + Random.Shared.Next(1, 10)).ConfigureAwait(false);
            }

            lock (_applyDataLock)
            {
                _runningApplyDataTasks.Remove(pair); // ensure we always remove the entry, pass or fail
            }
        }
    }

    private async Task CheckForDeferredPairDataApplication(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_isConnected && !_isZoning)
                {
                    foreach (Pair pair in _deferredPairDataApplications.Keys)
                    {
                        lock (_deferredApplicationLock) // this gets cleared when you zone, we need to not be acting on it while it gets cleared
                        {
                            if (pair.CanApplyModdedData && !DeferringDataApplications && _deferredPairDataApplications.TryRemove(pair, out var queuedData))
                            {
                                Logger.LogTrace("Pending deferred pair data applications remaining: {count}", _deferredPairDataApplications.Count);
                                Logger.LogDebug("Pair is no longer deferred and has data application: {pair}", pair.PairUIDName);
                                pair.PublishEvent(nameof(PairManager), "Resuming deferred character data application.", coalesce: true);
                                if (queuedData.Dto.AddonPlugin != null)
                                {
                                    _ = _pairManager.RunPairWorkAsync(() => pair.ApplyAddonPluginUpdate(queuedData.Dto, PipelineToken));
                                }
                                else
                                {
                                    AddApplyDataToQueue(pair, queuedData);
                                }
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to process deferred pair data applications");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        UnsubscribeAll();
        var pairWork = _pairManager.PendingPairWork;
        var pending = Task.WhenAll(_dataApplicationManagerTask, _pendingDeferredTask, pairWork);
        try
        {
            await pending.WaitAsync(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (pending.IsCanceled)
        {
            // normal shutdown
        }
        catch (Exception ex) when (ex is TimeoutException || ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            Logger.LogWarning("Pair work still running during shutdown. Application: {application}, deferred: {deferred}, pair tasks: {pairs}",
                !_dataApplicationManagerTask.IsCompleted, !_pendingDeferredTask.IsCompleted, !pairWork.IsCompleted);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(pending.Exception ?? ex, "Pair background tasks failed during disposal");
        }

        await RevertPairsOnShutdownAsync(cancellationToken).ConfigureAwait(false);
        ClearDataApplicationQueues();
    }
}

