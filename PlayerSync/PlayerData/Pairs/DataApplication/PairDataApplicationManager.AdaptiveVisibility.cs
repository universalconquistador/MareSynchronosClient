using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.Interop.Ipc.Enums;
using MareSynchronos.Services.Configuration;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.VramTools;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.PlayerData.Pairs;

public sealed partial class PairDataApplicationManager
{
    private readonly Dictionary<Pair, long> _loadedPairs = [];
    private Dictionary<Pair, (int Priority, float Distance)> _nearbyPairs = [];
    private VramSystemData? _adaptiveMemory;
    private VramSystemData? _deviceStats;
    private int _deviceStatsRefreshRequested;
    private volatile List<Pair>? _adaptivePruneCandidates;
    private long _lastAdaptiveScan;
    private long _nextAdaptiveCheck;
    private bool _adaptiveVisibilityWasEnabled;

    public VramSystemData? DeviceStats => Volatile.Read(ref _deviceStats);
    private VramSystemData? AdaptiveMemory => Volatile.Read(ref _adaptiveMemory);
    private bool IsAdaptiveVisibilityEnabled => _performanceConfigurationManager.IsAdaptiveVisibilityEnabled(_dalamudUtilService.IsInInstancedContent);

    public void RequestDeviceStatsRefresh()
    {
        Volatile.Write(ref _deviceStatsRefreshRequested, 1);
    }

    public void RefreshAdaptiveVisibility()
    {
        Interlocked.Exchange(ref _lastAdaptiveScan, 0);
    }

    public bool CanApplyAdaptiveFiltering(Pair pair) => IsAdaptiveVisibilityEnabled && !pair.IsManuallyFiltered && pair.IpcFilter == PairFilterType.None && !BypassAdaptiveFiltering(pair);

    private void ResetAdaptiveVisibility()
    {
        lock (_applyDataLock)
        {
            SetAdaptivePruneCandidates(null);
            _loadedPairs.Clear();
            _nearbyPairs.Clear();
            Volatile.Write(ref _adaptiveMemory, null);
            _nextAdaptiveCheck = 0;
            RefreshAdaptiveVisibility();
        }

        _playerPerformanceService.ClearAdaptiveFileSizes();
    }

    private bool BypassAdaptiveFiltering(Pair pair) => _pairManager.IsDj(pair) || _performanceConfigurationManager.BypassAdaptiveFiltering(pair.UserData, pair.IsDirectlyPaired);

    private (int Priority, float Distance) GetAdaptivePriority(Pair pair)
    {
        var (priority, distance) = _nearbyPairs.GetValueOrDefault(pair, (2, float.PositiveInfinity));

        return (HasTopLoadingPriority(pair) ? -2 : _performanceConfigurationManager.HasOverride(PairOverrideList.PairVisibility, pair.UserData) ? -1 : priority, distance);
    }

    private IEnumerable<Pair> OrderAdaptivePairs(IEnumerable<Pair> pairs)
    {
        var ordered = pairs.Select(pair => (Pair: pair, Key: GetAdaptivePriority(pair), Triangles: Volatile.Read(ref pair.AdaptiveTriangleCount)))
            .OrderBy(entry => entry.Key).ThenByDescending(entry => _loadedPairs.ContainsKey(entry.Pair));
        if (!_performanceConfig.Current.IncludeTriangleCountInAdaptiveVisibility)
        {
            return ordered.Select(entry => entry.Pair);
        }

        // A three yalm comparison isn't transitive, we start at the far end and only move heavier pairs past eligible ones
        var rankedPairs = ordered.ToArray();
        for (int i = rankedPairs.Length - 2; i >= 0; i--)
        {
            var closerPair = rankedPairs[i];
            int insertionIndex = i;
            while (insertionIndex + 1 < rankedPairs.Length)
            {
                var fartherPair = rankedPairs[insertionIndex + 1];
                if (closerPair.Key.Priority != fartherPair.Key.Priority || !float.IsFinite(fartherPair.Key.Distance) || fartherPair.Key.Distance - closerPair.Key.Distance > 3f
                    || fartherPair.Triangles < 0 || closerPair.Triangles <= fartherPair.Triangles)
                {
                    break;
                }

                rankedPairs[insertionIndex++] = fartherPair;
            }
            rankedPairs[insertionIndex] = closerPair;
        }

        return rankedPairs.Select(entry => entry.Pair);
    }

    // we need to subtract exempt pairs so we have a proper cap to how many pairs we can load
    // if the limit is set to 10 and we have 10+ exempt direct pairs, 0 other pairs get to load, etc.
    private int GetAdaptivePairLimit()
    {
        int limit = Math.Clamp(_performanceConfig.Current.MaxLoadedPairs, 0, 100);
        if (limit == 0)
        {
            return int.MaxValue;
        }

        int exempt = _nearbyPairs.Keys.Count(pair => pair.IsOnline && pair.IsPaired && !pair.IsPaused && !pair.UserPair.OtherPermissions.IsPaused()
            && !pair.IsFilteredByThreshold && BypassAdaptiveFiltering(pair));

        return Math.Max(0, limit - exempt);
    }

    private bool CanLoadAdaptiveAppearance(Pair pair, bool checkEstimatedBytes = false)
    {
        var memory = AdaptiveMemory;
        if (memory != null)
        {
            var replacementBytesAvailable = _playerPerformanceService.GetAdaptiveMemoryAllottedValues(memory);
            long estimatedBytes = checkEstimatedBytes ? Volatile.Read(ref pair.AdaptiveAppearanceBytes) : 0;
            if (replacementBytesAvailable.OverLimit || (estimatedBytes > 0 && estimatedBytes > replacementBytesAvailable.AvailableBytes - _loadedPairs.Values.Sum()))
            {
                return false;
            }
        }

        if (_loadedPairs.ContainsKey(pair))
        {
            return true;
        }

        int limit = GetAdaptivePairLimit();

        return limit == int.MaxValue || _loadedPairs.Keys.Count(loaded => loaded.IsVisible && !BypassAdaptiveFiltering(loaded)) < limit;
    }

    private static long GetAdaptiveReclaimableBytes(Pair pair)
    {
        return pair.HasAppliedUnfilteredAppearance ? Math.Max(0, Volatile.Read(ref pair.AdaptiveAppearanceBytes)) : 0;
    }

    private HashSet<Pair> SelectAdaptivePairs(Pair[] pairOrder, Pair[] loadedPairs, int limit, long? availableBytes)
    {
        var selectedPairs = loadedPairs.Take(limit).ToHashSet();
        int pairsLoaded = selectedPairs.Count;
        long? available = availableBytes - _loadedPairs.Values.Sum() + loadedPairs.Skip(pairsLoaded).Sum(GetAdaptiveReclaimableBytes);

        int higherRankedLoaded = 0;
        foreach (var pair in pairOrder)
        {
            // loadedPairs is a subsequence of pairOrder. Only replace entries we haven't passed yet.
            if (_loadedPairs.ContainsKey(pair))
            {
                higherRankedLoaded++;

                continue;
            }

            if (!pair.IsModelReady || pair.IsFilteredByThreshold || _deferredPairDataApplications.ContainsKey(pair))
            {
                continue;
            }

            var priority = GetAdaptivePriority(pair);
            long bytes = Math.Max(0, Volatile.Read(ref pair.AdaptiveAppearanceBytes));
            long? replacementBytesAvailable = available;
            int remainingLoaded = pairsLoaded;
            int remainingCount = selectedPairs.Count;
            // get memory from lowest ranked to be replaced
            while ((remainingCount >= limit || (bytes > 0 && bytes > replacementBytesAvailable)) && remainingLoaded > higherRankedLoaded)
            {
                replacementBytesAvailable += GetAdaptiveReclaimableBytes(loadedPairs[--remainingLoaded]);
                remainingCount--;
            }

            if (remainingCount >= limit || (bytes > 0 && bytes > replacementBytesAvailable))
            {
                Logger.LogTrace("[ADAPTIVE] Keeping {pair} filtered. Priority: {priority} Distance: {distance:F1} Estimated Bytes: {bytes} Available After Replacement: {availableBytes} Limit: {limit}", 
                    pair.PairUIDName, priority.Priority, priority.Distance, bytes, replacementBytesAvailable, limit);

                continue;
            }

            for (int i = remainingLoaded; i < pairsLoaded; i++)
            {
                selectedPairs.Remove(loadedPairs[i]);
            }

            pairsLoaded = remainingLoaded;
            available = replacementBytesAvailable - bytes;
            selectedPairs.Add(pair);
            Logger.LogTrace("[ADAPTIVE] Selected {pair}. Priority: {priority} Distance: {distance:F1} Estimated Bytes: {bytes}", pair.PairUIDName, priority.Priority, priority.Distance, bytes);
        }

        return selectedPairs;
    }

    private void CheckAdaptiveMemory(Pair pair, long? bytes)
    {
        lock (_applyDataLock)
        {
            var memory = AdaptiveMemory;
            if (memory != null)
            {
                var replacementBytesAvailable = _playerPerformanceService.GetAdaptiveMemoryAllottedValues(memory);
                long available = replacementBytesAvailable.AvailableBytes - _loadedPairs.Values.Sum();
                if (replacementBytesAvailable.OverLimit || !bytes.HasValue || (bytes.Value > 0 && bytes.Value > available))
                {
                    throw new PairDataApplicationException(PairDataExceptionReason.AdaptiveVisibilityLimit, "The appearance exceeds the available adaptive memory available!");
                }
            }

            if (_loadedPairs.TryGetValue(pair, out long pendingBytes))
            {
                _loadedPairs[pair] = pendingBytes + bytes.GetValueOrDefault();
            }
        }
    }

    private async Task<bool> FilterAdaptiveAppearanceAsync(Pair pair, CharacterData? incoming, bool force, bool filter, CancellationToken cancellationToken)
    {
        if (!CanApplyAdaptiveFiltering(pair))
        {
            return false;
        }

        var cached = incoming != null ? pair.GetCopyOfPairCharacterData(includePending: true) : null;
        if (incoming != null && !string.Equals(cached?.DataHash.Value, incoming.DataHash.Value, StringComparison.Ordinal))
        {
            Interlocked.Exchange(ref pair.AdaptiveAppearanceBytes, -1);
        }

        lock (_applyDataLock)
        {
            if (filter || !_isConnected || _isZoning || !pair.IsVisible || !CanLoadAdaptiveAppearance(pair))
            {
                return true;
            }

            _loadedPairs.TryAdd(pair, 0);
        }

        if (AdaptiveMemory == null)
        {
            return false;
        }

        if (incoming == null)
        {
            cached = pair.GetCopyOfPairCharacterData(includePending: true);
        }

        var data = incoming ?? cached;
        if (data != null)
        {
            try
            {
                var applied = !force && pair.HasAppliedUnfilteredAppearance ? cached : null;
                var (total, additional) = await _playerPerformanceService.GetAdaptiveAppearanceBytesAsync(data, applied, cancellationToken).ConfigureAwait(false);
                Interlocked.Exchange(ref pair.AdaptiveAppearanceBytes, total ?? -1);
                if (CanApplyAdaptiveFiltering(pair))
                {
                    CheckAdaptiveMemory(pair, additional);
                }
            }
            catch (PairDataApplicationException ex) when (ex.Reason == PairDataExceptionReason.AdaptiveVisibilityLimit)
            {
                Logger.LogDebug("[ADAPTIVE] Deferring the appearance for {pair}. Reason: {reason}", pair.PairUIDName, ex.Message);

                return true;
            }
        }

        return false;
    }

    private void AdaptiveAppearanceApplicationEnd(Pair pair)
    {
        lock (_applyDataLock)
        {
            if (_isConnected && !_isZoning && pair.IsOnline && pair.IsVisible && pair.HasAppliedUnfilteredAppearance && CanApplyAdaptiveFiltering(pair))
            {
                _loadedPairs.TryAdd(pair, 0);
            }
            else
            {
                _loadedPairs.Remove(pair);
            }
        }
    }

    private async Task<VramSystemData?> GetDeviceStatsAsync(CancellationToken cancellationToken)
    {
        var stats = await _playerPerformanceService.CheckAdaptiveMemoryAsync(cancellationToken).ConfigureAwait(false);
        if (stats != null)
        {
            Volatile.Write(ref _deviceStats, stats);
        }

        return stats;
    }

    private void SetAdaptivePruneCandidates(List<Pair>? candidates)
    {
        lock (_applyDataLock)
        {
            if (_adaptivePruneCandidates == null && candidates != null)
            {
                Mediator.Subscribe<FrameworkUpdateMessage>(this, _ => PruneAdaptivePairOnFramework());
            }
            else if (_adaptivePruneCandidates != null && candidates == null)
            {
                Mediator.Unsubscribe<FrameworkUpdateMessage>(this);
            }

            _adaptivePruneCandidates = candidates;
        }
    }

    private void PruneAdaptivePairOnFramework()
    {
        lock (_applyDataLock)
        {
            if (_adaptivePruneCandidates is not { } candidates)
            {
                return;
            }
            if (!_isConnected || _isZoning || !IsAdaptiveVisibilityEnabled || DeferringDataApplications || _dalamudUtilService.IsSyncPausedByDuty || _dalamudUtilService.IsSyncPausedByPvP
                || AdaptiveMemory is not { } memory || !_playerPerformanceService.GetAdaptiveMemoryAllottedValues(memory).OverLimit)
            {
                SetAdaptivePruneCandidates(null);

                return;
            }
            if (_runningApplyDataTasks.Count >= _maxConcurrentApplyData)
            {
                return;
            }

            // The scan orders pairs from highest to lowest priority
            for (int i = candidates.Count - 1; i >= 0; i--)
            {
                var pair = candidates[i];
                if (!pair.IsOnline || !pair.IsVisible || !pair.IsPaired || pair.IsPaused || pair.UserPair.OtherPermissions.IsPaused() || !pair.HasAppliedUnfilteredAppearance || pair.ShouldFilterMods || BypassAdaptiveFiltering(pair))
                {
                    candidates.RemoveAt(i);

                    continue;
                }
                if (!pair.CanApplyModdedData || _runningApplyDataTasks.Contains(pair) || _deferredPairDataApplications.ContainsKey(pair) || _applyQueuedDataQueue.ContainsKey(pair) || _pendingAppearanceReapplies.ContainsKey(pair))
                {
                    continue;
                }

                candidates.RemoveAt(i);
                _runningApplyDataTasks.Add(pair);
                var (priority, distance) = GetAdaptivePriority(pair);
                Logger.LogDebug("[ADAPTIVE] Filtering {pair}. Priority: {priority} Distance: {distance:F1}.", pair.PairUIDName, priority, distance);
                // The normal pipeline checks the latest budget again before applying the cached appearance
                var token = PipelineToken;
                _ = _pairManager.RunPairWorkAsync(() => Task.Run(() => ApplyPairDataAsync(pair, queuedData: null, force: false, filterAppearance: false, loadMode: AppearanceLoadMode.Normal, token)));

                if (candidates.Count == 0)
                {
                    SetAdaptivePruneCandidates(null);
                }

                return;
            }

            SetAdaptivePruneCandidates(null);
        }
    }

    private async Task UpdateAdaptiveVisibilityAsync(CancellationToken managerCancellationToken)
    {
        bool refreshDeviceStats = Interlocked.Exchange(ref _deviceStatsRefreshRequested, 0) != 0;
        bool canUpdatePairs = _isConnected && !_isZoning;
        if (!canUpdatePairs || !IsAdaptiveVisibilityEnabled)
        {
            if (canUpdatePairs && _adaptiveVisibilityWasEnabled)
            {
                _adaptiveVisibilityWasEnabled = false;
                ResetAdaptiveVisibility();
                foreach (var pair in _pairManager.EnumerateOnlinePairs().Where(pair => pair.IsFilteredByAdaptiveVisibility && pair.IpcFilter == PairFilterType.None))
                {
                    QueueAppearanceReapply(pair);
                }
            }

            if (refreshDeviceStats)
            {
                await GetDeviceStatsAsync(managerCancellationToken).ConfigureAwait(false);
            }

            return;
        }

        var config = _performanceConfig.Current;
        var cancellationToken = PipelineToken;
        long now = Environment.TickCount64;
        int interval = Math.Clamp(config.PairVisibilityUpdateFrequencySeconds, 15, 120);
        long lastScan = Volatile.Read(ref _lastAdaptiveScan);
        bool scanDue = !_adaptiveVisibilityWasEnabled || lastScan == 0 || now - lastScan >= interval * 1000L;
        bool canScan = scanDue && !DeferringDataApplications && !_dalamudUtilService.IsSyncPausedByDuty && !_dalamudUtilService.IsSyncPausedByPvP;
        _adaptiveVisibilityWasEnabled = true;
        bool refreshNearby = canScan || now >= _nextAdaptiveCheck;
        var vramData = AdaptiveMemory;
        if (refreshNearby || _adaptivePruneCandidates != null)
        {
            vramData = await GetDeviceStatsAsync(cancellationToken).ConfigureAwait(false);
            lock (_applyDataLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (vramData != null)
                {
                    Volatile.Write(ref _adaptiveMemory, vramData);
                }
                if (vramData == null || !_playerPerformanceService.GetAdaptiveMemoryAllottedValues(vramData).OverLimit)
                {
                    SetAdaptivePruneCandidates(null);
                }
            }
        }
        if (refreshNearby)
        {
            _nextAdaptiveCheck = now + 1000;
            var nearby = await _dalamudUtilService.RunOnFrameworkThread(_dalamudUtilService.GetVisiblePairLoadingInfoOnFramework, cancellationToken: cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            lock (_applyDataLock)
            {
                _nearbyPairs = [];
                foreach (var player in nearby)
                {
                    // manual and IPC filters stay out of automatic loading and the pair limit
                    if (_pairManager.TryGetPairByIdent(player.Ident, out var pair) && pair != null && !pair.IsManuallyFiltered && pair.IpcFilter == PairFilterType.None)
                    {
                        _nearbyPairs[pair] = (player.Priority, player.Distance);
                    }
                }

                foreach (var pair in _loadedPairs.Keys.ToArray())
                {
                    if (!pair.IsOnline || !pair.IsVisible || !CanApplyAdaptiveFiltering(pair))
                    {
                        _loadedPairs.Remove(pair);
                    }
                    else if (vramData != null && !pair.HasDataApplicationTaskRunning)
                    {
                        _loadedPairs[pair] = 0;
                    }
                }
                foreach (var pair in _nearbyPairs.Keys.Where(pair => pair.IsVisible && pair.HasAppliedUnfilteredAppearance && !BypassAdaptiveFiltering(pair)))
                {
                    _loadedPairs.TryAdd(pair, 0);
                }
            }
        }

        if (!canScan || !IsAdaptiveVisibilityEnabled)
        {
            return;
        }

        lock (_applyDataLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Exchange(ref _lastAdaptiveScan, now);
            var lastKnownMemory = vramData ?? AdaptiveMemory;
            (bool OverLimit, long? AvailableBytes) replacementBytesAvailable = lastKnownMemory == null ? (false, null) : _playerPerformanceService.GetAdaptiveMemoryAllottedValues(lastKnownMemory);
            var pairs = _nearbyPairs.Keys.Where(pair => pair.IsOnline && pair.IsVisible && pair.IsPaired && pair.HasCachedData && !pair.IsPaused && !pair.UserPair.OtherPermissions.IsPaused()).ToArray();
            var pairsToCheck = OrderAdaptivePairs(pairs.Where(pair => !BypassAdaptiveFiltering(pair) && !pair.ShouldFilterMods && !pair.IsFilteredByThreshold
                && (!replacementBytesAvailable.OverLimit || pair.HasAppliedUnfilteredAppearance))).ToArray();
            // an exemption can change before the next periodic check updates the loaded pairs
            foreach (var pair in pairsToCheck.Where(pair => pair.HasAppliedUnfilteredAppearance))
            {
                _loadedPairs.TryAdd(pair, 0);
            }

            var loadedPairs = pairsToCheck.Where(_loadedPairs.ContainsKey).ToArray();
            int limit = GetAdaptivePairLimit();
            SetAdaptivePruneCandidates(vramData != null && replacementBytesAvailable.OverLimit && loadedPairs.Length > 0 ? [.. loadedPairs] : null);
            var pairsToLoad = replacementBytesAvailable.OverLimit ? loadedPairs.ToHashSet()
                : SelectAdaptivePairs(pairsToCheck, loadedPairs, limit, replacementBytesAvailable.AvailableBytes);
            foreach (var pair in loadedPairs)
            {
                if (!pairsToLoad.Contains(pair))
                {
                    QueueAppearanceReapply(pair, filterAppearance: true);
                    var (priority, distance) = GetAdaptivePriority(pair);
                    Logger.LogDebug("[ADAPTIVE] Filtering {pair}. Priority: {priority} Distance: {distance:F1}.", pair.PairUIDName, priority, distance);
                }
                else if (_pendingAppearanceReapplies.TryGetValue(pair, out var pending) && pending.Filter)
                {
                    _pendingAppearanceReapplies[pair] = (pending.Force, false, pending.LoadMode);
                }
            }
            foreach (var pair in pairs.Where(pair => (pairsToLoad.Contains(pair) && !_loadedPairs.ContainsKey(pair)) || (pair.IsFilteredByAdaptiveVisibility && BypassAdaptiveFiltering(pair))))
            {
                QueueAppearanceReapply(pair);
            }

            Logger.LogTrace("[ADAPTIVE] Checked {count} pairs. Loaded: {loaded} Limit: {limit} Over Memory: {overMemory} Scan Interval: {interval}.",
                pairsToCheck.Length, loadedPairs.Length, config.MaxLoadedPairs, replacementBytesAvailable.OverLimit, interval);
        }
    }
}
