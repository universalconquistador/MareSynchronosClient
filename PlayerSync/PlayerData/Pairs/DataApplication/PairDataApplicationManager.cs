using Dalamud.Plugin.Services;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.API.Dto.User;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.MareConfiguration;
using MareSynchronos.Services;
using MareSynchronos.Services.Events;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace MareSynchronos.PlayerData.Pairs;

public sealed partial class PairDataApplicationManager : DisposableMediatorSubscriberBase
{
    private sealed record CharacterDataApplication(OnlineUserCharaDataDto Dto, long DataApplicationSequence)
    {
        public HashSet<AddonPlugin>? Addons { get; init; } = Dto.AddonPlugin is { } plugin ? [plugin] : null;

        public CharacterDataApplication Merge(CharacterDataApplication next)
        {
            if (DataApplicationSequence > next.DataApplicationSequence)
            {
                return next.Merge(this);
            }

            if (next.Addons == null)
            {
                return next;
            }

            var data = Dto.CharaData;
            foreach (var addon in next.Addons)
            {
                data = data.WithAddon(addon, next.Dto.CharaData);
            }

            return this with { Dto = Dto with { CharaData = data }, DataApplicationSequence = next.DataApplicationSequence, Addons = Addons == null ? null : [.. Addons, .. next.Addons] };
        }
    }

    private readonly MareConfigService _configurationService;
    private readonly PairManager _pairManager;
    private readonly CancellationToken _applicationStopping;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly IpcManager _ipcManager;

    private readonly Lock _applyDataLock = new();
    private readonly Dictionary<Pair, CharacterDataApplication> _queuedData = [];
    private readonly HashSet<Pair> _runningApplyDataTasks = [];
    private readonly Dictionary<Pair, (bool Force, AppearanceLoadMode LoadMode)> _pendingReapplies = [];

    private CancellationTokenSource? _dataApplicationPipelineTopLevelCts = new();
    private readonly Task _dataApplicationManagerTask;
    private int _maxConcurrentApplyData;

    private long _dataApplicationSequence = 0;
    private bool _isZoning = false;
    private bool _isConnected = false;
    private bool _isPlayerIdle = false;

    public PairDataApplicationManager(ILogger<PairDataApplicationManager> logger, DalamudUtilService dalamudUtilService, IpcManager ipcManager,
        MareConfigService configurationService, MareMediator mediator, PairManager pairManager, IFramework framework, IHostApplicationLifetime lifetime)
        : base(logger, mediator)
    {
        _framework = framework;
        _applicationStopping = lifetime.ApplicationStopping;
        _configurationService = configurationService;
        _dalamudUtilService = dalamudUtilService;
        _ipcManager = ipcManager;
        _pairManager = pairManager;
        _maxConcurrentApplyData = _configurationService.Current.MaxConcurrentApplications < 1 ? 1 : _configurationService.Current.MaxConcurrentApplications;

        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => UpdatePendingPairRevertsOnFramework());
        Mediator.Subscribe<ReapplyCachedPairDataMessage>(this, msg => QueueAppearanceReapply(msg.Pair, msg.ForceApplyMods, msg.LoadMode));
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
            lock (_applyDataLock)
            {
                _queuedData.Remove(msg.Pair);
                _pendingReapplies.Remove(msg.Pair);
            }
        });
        Mediator.Subscribe<ConnectedMessage>(this, (_) => _isConnected = !IsStopping);
        Mediator.Subscribe<ZoneSwitchEndMessage>(this, (_) => _isZoning = false);
        Mediator.Subscribe<PlayerIdleStartMessage>(this, _ => _isPlayerIdle = true);
        Mediator.Subscribe<PlayerIdleEndMessage>(this, _ => _isPlayerIdle = false);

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

        string received = dto.AddonPlugin.HasValue ? $"Received {dto.AddonPlugin} data." : "Received full character data.";
        pair.PublishEvent(nameof(PairManager), received, coalesce: dto.AddonPlugin.HasValue);
        if (dto.AddonPlugin is { } addon && pair.HasCachedData && pair.CanApplyModdedData && CanApply(pair) && !DeferringDataApplications)
        {
            bool immediate;
            lock (_applyDataLock)
            {
                immediate = !_queuedData.ContainsKey(pair) && !_pendingReapplies.ContainsKey(pair) && _runningApplyDataTasks.Add(pair);
            }

            if (immediate)
            {
                _ = _pairManager.RunPairWorkAsync(async () =>
                {
                    try
                    {
                        await pair.ApplyAddonPluginUpdate(addon, dto.CharaData, PipelineToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        lock (_applyDataLock)
                        {
                            _runningApplyDataTasks.Remove(pair);
                        }
                    }
                });

                return;
            }
        }

        QueueData(pair, new(dto, Interlocked.Increment(ref _dataApplicationSequence)));
    }

    private bool CanApply(Pair pair)
    {
        return _isConnected && !_isZoning && pair.IsOnline && !pair.IsPaused && !pair.UserPair.OtherPermissions.IsPaused()
            && !_dalamudUtilService.IsSyncPausedByDuty && !_dalamudUtilService.IsSyncPausedByPvP;
    }

    public bool HasNewerFullUpdate(Pair pair, long sequence)
    {
        lock (_applyDataLock)
        {
            return _queuedData.TryGetValue(pair, out var queued) && queued.Addons == null && queued.DataApplicationSequence > sequence;
        }
    }

    private void ClearDataApplicationQueues(bool clearAppearanceReapplies = true)
    {
        lock (_applyDataLock)
        {
            _queuedData.Clear();
            if (clearAppearanceReapplies)
            {
                _pendingReapplies.Clear();
            }
        }
    }

    private void QueueAppearanceReapply(Pair pair, bool force = false, AppearanceLoadMode loadMode = AppearanceLoadMode.Normal)
    {
        lock (_applyDataLock)
        {
            if (!IsStopping && _isConnected && pair.IsOnline && (pair.HasCachedData || loadMode != AppearanceLoadMode.Normal))
            {
                var pending = _pendingReapplies.GetValueOrDefault(pair);
                if (loadMode == AppearanceLoadMode.Normal)
                {
                    loadMode = pending.LoadMode;
                }

                _pendingReapplies[pair] = (force || pending.Force || loadMode != AppearanceLoadMode.Normal, loadMode);
            }
        }
    }

    private void QueueData(Pair pair, CharacterDataApplication? incomingQueuedData, bool force = false, AppearanceLoadMode loadMode = AppearanceLoadMode.Normal)
    {
        if (incomingQueuedData == null || force || loadMode != AppearanceLoadMode.Normal)
        {
            QueueAppearanceReapply(pair, force, loadMode);
        }

        if (incomingQueuedData == null)
        {
            return;
        }

        bool deferred;
        lock (_applyDataLock)
        {
            if (IsStopping)
            {
                return;
            }

            if (_queuedData.TryGetValue(pair, out var pending))
            {
                _queuedData[pair] = pending.Merge(incomingQueuedData);

                return;
            }

            _queuedData[pair] = incomingQueuedData;
            deferred = !pair.CanApplyModdedData || DeferringDataApplications;
        }

        if (deferred)
        {
            pair.PublishEvent(nameof(PairManager), $"Character data application deferred {DeferralReason ?? "until the player is available"}.", coalesce: true);
        }

        var status = deferred ? DataApplicationStatus.Deferred : DataApplicationStatus.Queued;
        Mediator.Publish(new EventMessage(new DataApplicationEvent(Guid.Empty, status, pair.PlayerName, pair.UserData, nameof(QueueData), EventSeverity.Informational,
            $"Queueing data application for {pair.PairUIDName}.")));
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
                    if (!_isConnected || _isZoning)
                    {
                        await Task.Delay(150, cancellationToken).ConfigureAwait(false);

                        continue;
                    }

                    foreach (var (pair, queuedData, force, loadMode) in GetAvailableAndReadyDataApplications())
                    {
                        _ = _pairManager.RunPairWorkAsync(() => ApplyPairDataAsync(pair, queuedData, force, loadMode, PipelineToken));
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private IReadOnlyList<(Pair Pair, CharacterDataApplication? Data, bool Force, AppearanceLoadMode LoadMode)> GetAvailableAndReadyDataApplications()
    {
        lock (_applyDataLock)
        {
            if (_runningApplyDataTasks.Count >= _maxConcurrentApplyData || (_queuedData.Count == 0 && _pendingReapplies.Count == 0)
                || DeferringDataApplications || _dalamudUtilService.IsSyncPausedByDuty || _dalamudUtilService.IsSyncPausedByPvP)
            {
                return [];
            }

            List<(Pair, CharacterDataApplication?, bool, AppearanceLoadMode)> applications = [];
            var ready = _queuedData.Keys.Union(_pendingReapplies.Keys)
                .Where(pair => !_runningApplyDataTasks.Contains(pair) && pair.IsOnline && !pair.IsPaused && !pair.UserPair.OtherPermissions.IsPaused() && pair.CanApplyModdedData)
                .OrderByDescending(pair => pair.IsDirectlyPaired ? _queuedData.GetValueOrDefault(pair)?.DataApplicationSequence ?? 0 : -1);

            foreach (var pair in ready.ToArray())
            {
                if (_runningApplyDataTasks.Count >= _maxConcurrentApplyData)
                {
                    break;
                }

                bool hasDto = _queuedData.TryGetValue(pair, out var data);
                bool reapply = _pendingReapplies.TryGetValue(pair, out var request);
                var (force, loadMode) = request;
                if (reapply && data?.Addons != null && pair.ReceivedData is { } source)
                {
                    var full = new CharacterDataApplication(new(pair.UserData, source), -1);
                    data = full.Merge(data);
                }
                if (!hasDto && !pair.HasCachedData)
                {
                    _pendingReapplies.Remove(pair);

                    continue;
                }

                _queuedData.Remove(pair);
                _pendingReapplies.Remove(pair);
                _runningApplyDataTasks.Add(pair);
                applications.Add((pair, data, force, loadMode));
            }

            return applications;
        }
    }

    // This handles running and awaiting the data application pipeline
    private async Task ApplyPairDataAsync(Pair pair, CharacterDataApplication? queuedData, bool force, AppearanceLoadMode loadMode, CancellationToken cancellationToken)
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

            if (!CanApply(pair) || !pair.CanApplyModdedData || DeferringDataApplications)
            {
                QueueData(pair, queuedData, force, loadMode);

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
            cancellationToken.ThrowIfCancellationRequested();
            if (queuedData?.Addons is { } addons)
            {
                foreach (var addon in addons)
                {
                    await pair.ApplyAddonPluginUpdate(addon, queuedData.Dto.CharaData, cancellationToken).ConfigureAwait(false);
                }

                if (!force && !forceLoad)
                {
                    return;
                }

                queuedData = null;
            }

            if (queuedData == null)
            {
                await pair.ApplyCachedDataAsync(applicationBase, cancellationToken, force, loadMode).ConfigureAwait(false);
            }
            else
            {
                await pair.ApplyDataAsync(applicationBase, queuedData.Dto, queuedData.DataApplicationSequence, cancellationToken, force, loadMode).ConfigureAwait(false);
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
                QueueAppearanceReapply(pair, force, loadMode);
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
                QueueData(pair, queuedData, force, loadMode);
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

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        UnsubscribeAll();
        var pairWork = _pairManager.PendingPairWork;
        var pending = Task.WhenAll(_dataApplicationManagerTask, pairWork);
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
            Logger.LogWarning("Pair work still running during shutdown. Application: {application}, pair tasks: {pairs}",
                !_dataApplicationManagerTask.IsCompleted, !pairWork.IsCompleted);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(pending.Exception ?? ex, "Pair background tasks failed during disposal");
        }

        await RevertPairsOnShutdownAsync(cancellationToken).ConfigureAwait(false);
        ClearDataApplicationQueues();
    }
}

