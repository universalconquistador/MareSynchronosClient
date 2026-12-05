using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Extensions;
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
    private long _nextAdaptiveScan;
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
        Interlocked.Exchange(ref _nextAdaptiveScan, 0);
    }

    private void ResetAdaptiveVisibility()
    {
        lock (_applyDataLock)
        {
            _loadedPairs.Clear();
            _nearbyPairs.Clear();
            Volatile.Write(ref _adaptiveMemory, null);
            _nextAdaptiveCheck = 0;
            RefreshAdaptiveVisibility();
        }

        _playerPerformanceService.ClearAdaptiveFileSizes();
    }

    private bool BypassAdaptiveFiltering(Pair pair) => _performanceConfigurationManager.BypassAdaptiveFiltering(pair.UserData, pair.IsDirectlyPaired);

    private (int Priority, float Distance) GetAdaptivePriority(Pair pair)
    {
        var (priority, distance) = _nearbyPairs.GetValueOrDefault(pair, (2, float.PositiveInfinity));

        return (pair.IsDirectlyPaired ? -2 : BypassAdaptiveFiltering(pair) ? -1 : priority, distance);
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

        int exempt = _nearbyPairs.Keys.Count(pair => pair.IsOnline && pair.IsPaired && !pair.IsPaused && !pair.UserPair.OtherPermissions.IsPaused() && BypassAdaptiveFiltering(pair));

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

        foreach (var pair in pairOrder)
        {
            if (_loadedPairs.ContainsKey(pair) || !pair.IsModelReady || pair.IsFilteredByThreshold || _deferredPairDataApplications.ContainsKey(pair))
            {
                continue;
            }

            var priority = GetAdaptivePriority(pair);
            long bytes = Math.Max(0, Volatile.Read(ref pair.AdaptiveAppearanceBytes));
            long? replacementBytesAvailable = available;
            int remainingLoaded = pairsLoaded;
            int remainingCount = selectedPairs.Count;
            // get memory from lowest ranked to be replaced
            while ((remainingCount >= limit || (bytes > 0 && bytes > replacementBytesAvailable)) && remainingLoaded > 0 && GetAdaptivePriority(loadedPairs[remainingLoaded - 1]).CompareTo(priority) > 0)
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
        if (!IsAdaptiveVisibilityEnabled || BypassAdaptiveFiltering(pair) || pair.IsVanillaAppearanceEnforced)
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
                CheckAdaptiveMemory(pair, additional);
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
            if (IsAdaptiveVisibilityEnabled && _isConnected && !_isZoning && pair.IsOnline && pair.IsVisible && pair.HasAppliedUnfilteredAppearance && !BypassAdaptiveFiltering(pair))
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
                foreach (var pair in _pairManager.GetOnlineUserPairs().Where(pair => pair.IsFilteredByAdaptiveVisibility))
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
        var cancellationToken = _dataApplicationPipelineTopLevelCts!.Token;
        _adaptiveVisibilityWasEnabled = true;
        long now = Environment.TickCount64;
        if (now >= _nextAdaptiveCheck)
        {
            _nextAdaptiveCheck = now + 1000; // check every 1000ms
            var vramData = await GetDeviceStatsAsync(cancellationToken).ConfigureAwait(false);
            var nearby = await _dalamudUtilService.RunOnFrameworkThread(_dalamudUtilService.GetVisiblePairLoadingInfoOnFramework).WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            lock (_applyDataLock)
            {
                _nearbyPairs = [];
                foreach (var player in nearby)
                {
                    if (_pairManager.TryGetPairByIdent(player.Ident, out var pair) && pair != null)
                    {
                        _nearbyPairs[pair] = (player.Priority, player.Distance);
                    }
                }

                foreach (var pair in _loadedPairs.Keys.ToArray())
                {
                    if (!pair.IsOnline || !pair.IsVisible || BypassAdaptiveFiltering(pair))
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

                if (vramData != null)
                {
                    Volatile.Write(ref _adaptiveMemory, vramData);
                }
            }
        }

        if (!IsAdaptiveVisibilityEnabled || now < Volatile.Read(ref _nextAdaptiveScan) || DeferringDataApplications || _dalamudUtilService.IsSyncPausedByDuty || _dalamudUtilService.IsSyncPausedByPvP)
        {
            return;
        }

        int interval = Math.Clamp(config.PairVisibilityUpdateFrequencySeconds, 15, 120);
        Interlocked.Exchange(ref _nextAdaptiveScan, now + interval * 1000L);
        lock (_applyDataLock)
        {
            var memory = AdaptiveMemory;
            (bool OverLimit, long? AvailableBytes) replacementBytesAvailable = memory == null ? (false, null) : _playerPerformanceService.GetAdaptiveMemoryAllottedValues(memory);
            var pairs = _nearbyPairs.Keys.Where(pair => pair.IsOnline && pair.IsVisible && pair.IsPaired && pair.HasCachedData && !pair.IsPaused && !pair.UserPair.OtherPermissions.IsPaused())
                .OrderBy(GetAdaptivePriority).ToArray();
            var pairsToCheck = pairs.Where(pair => !BypassAdaptiveFiltering(pair) && !pair.IsVanillaAppearanceEnforced).ToArray();
            // an exemption can change before the next periodic check updates the loaded pairs
            foreach (var pair in pairsToCheck.Where(pair => pair.HasAppliedUnfilteredAppearance))
            {
                _loadedPairs.TryAdd(pair, 0);
            }

            var loadedPairs = pairsToCheck.Where(_loadedPairs.ContainsKey).ToArray();
            int limit = GetAdaptivePairLimit();
            var pairsToLoad = replacementBytesAvailable.OverLimit ? loadedPairs.Take(Math.Min(limit, Math.Max(0, loadedPairs.Length - 1))).ToHashSet() 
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
                    _pendingAppearanceReapplies[pair] = (pending.Force, false, pending.ForceLoad);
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
