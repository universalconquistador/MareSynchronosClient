using MareSynchronos.MareConfiguration;
using MareSynchronos.Services;
using MareSynchronos.Services.VramTools;
using Microsoft.Extensions.Logging;

namespace MareSynchronos.PlayerData.Pairs;

public sealed partial class PairDataApplicationManager
{
    private readonly PlayerPerformanceConfigService _performanceConfig;
    private readonly PlayerPerformanceService _performance;
    private readonly IVramSystemMonitor _monitor;
    private readonly Dictionary<Pair, long> _loadedPairs = [];
    private readonly Dictionary<Pair, (int Priority, float Distance)> _nearbyPairs = [];
    private volatile Task<VramSystemData?>? _reading;
    private long _nextReading;
    private long _nextSelection;
    private long _nextLocations;
    private volatile bool _statsRequested;
    private long? _availableBytes;
    private long _reservedBytes;
    private bool _waitingForCapacity;
    private volatile bool _refillSlots;
    private volatile bool _adaptiveEnabled;
    private volatile VramSystemData? _deviceStats;
    private volatile string _adaptivePairUsage = "0 / 0";

    public bool AdaptiveEnabled => _adaptiveEnabled;
    public bool UseAdaptiveTriangles => AdaptiveEnabled && _performanceConfig.Current.IncludeTriangleCountInAdaptiveVisibility;
    public VramSystemData? DeviceStats => _deviceStats;
    public string AdaptivePairUsage => _adaptivePairUsage;

    public void RequestDeviceStatsRefresh() => _statsRequested = true;

    public void RefreshAdaptiveVisibility() => Volatile.Write(ref _nextSelection, 0);

    public void ForgetAppearance(Pair pair)
    {
        lock (_applyDataLock)
        {
            if (_pendingReapplies.GetValueOrDefault(pair).LoadMode is AppearanceLoadMode.AdaptiveFilter or AppearanceLoadMode.AdaptiveRestore)
            {
                _pendingReapplies.Remove(pair);
            }

            ReleaseCapacity(pair);
        }
    }

    public bool BypassAdaptiveFiltering(Pair pair) => HasTopAdaptivePriority(pair) || pair.HasVisibilityOverride;

    public bool CanLoadAdaptiveAppearance(Pair pair, long additionalBytes)
    {
        lock (_applyDataLock)
        {
            if (!AdaptiveEnabled)
            {
                return true;
            }

            if (!CanAdmitAppearance(pair, additionalBytes))
            {
                return false;
            }

            long bytes = Math.Max(0, additionalBytes);
            _reservedBytes += bytes;
            _loadedPairs[pair] = _loadedPairs.GetValueOrDefault(pair) + bytes;

            return true;
        }
    }

    private void ResetAdaptiveVisibility()
    {
        ClearAdaptiveRequests();
        _loadedPairs.Clear();
        _reading = null;
        _nextReading = 0;
        _deviceStats = null;
        _adaptivePairUsage = "0 / 0";
        _reservedBytes = 0;
        _refillSlots = false;
        _availableBytes = null;
        _nextSelection = 0;
        _nextLocations = 0;
        _adaptiveEnabled = false;
    }

    private void CompleteAppearance(Pair pair, bool reserved)
    {
        lock (_applyDataLock)
        {
            _runningApplyDataTasks.Remove(pair);
            if (AdaptiveEnabled && pair.CanChangeAppearance && pair.HasAppliedUnfilteredAppearance)
            {
                _loadedPairs.TryAdd(pair, 0);

                return;
            }

            ReleaseCapacity(pair, reserved);
        }
    }

    private void ReleaseCapacity(Pair pair, bool reserved = false)
    {
        if (_loadedPairs.Remove(pair, out long bytes))
        {
            _waitingForCapacity = false;
            _reservedBytes -= bytes;
            if (reserved && pair.IsFilteredByAdaptiveVisibility && pair.AppearanceBytes > 0 && _availableBytes >= 0)
            {
                _refillSlots = true;
            }
        }
    }

    private void ClearAdaptiveRequests()
    {
        _waitingForCapacity = false;
        foreach (var (pair, request) in _pendingReapplies)
        {
            if (request.LoadMode is AppearanceLoadMode.AdaptiveFilter or AppearanceLoadMode.AdaptiveRestore)
            {
                _pendingReapplies.Remove(pair);
            }
        }
    }

    private int PairLimit => _performanceConfig.Current.MaxLoadedPairs switch { <= 0 => int.MaxValue, var limit => Math.Min(100, limit) };

    private bool CanAdmitAppearance(Pair pair, long bytes)
    {
        bool hasSlot = _loadedPairs.Count < PairLimit || _loadedPairs.ContainsKey(pair);
        bool hasMemory = _availableBytes is not { } free || free >= 0 && bytes >= 0 && (bytes == 0 || bytes <= free - _reservedBytes);

        return (hasSlot && hasMemory) || BypassAdaptiveFiltering(pair);
    }

    private async Task UpdatePrioritiesAsync(Pair[] pairs)
    {
        long now = Environment.TickCount64;
        if (now >= _nextLocations)
        {
            _nearbyPairs.Clear();
            _nextLocations = now + 1000;
        }

        if (!Array.Exists(pairs, pair => !_nearbyPairs.ContainsKey(pair)))
        {
            return;
        }

        try
        {
            await _dalamudUtilService.RunOnFrameworkThread(() => _dalamudUtilService.UpdatePairPriorities(pairs, _nearbyPairs), _applicationStopping).ConfigureAwait(false);
        }
        catch (Exception ex) when (!_applicationStopping.IsCancellationRequested)
        {
            Logger.LogDebug(ex, "Could not read pair positions");
        }

        if (_dalamudUtilService.IsOnFrameworkThread)
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }
    }

    private bool HasTopAdaptivePriority(Pair pair) => pair.HasLoadingPriority || pair.IsBidirectionalPair && !_performanceConfig.Current.ApplyAdaptiveFilteringToDirectPairs;

    private (int Priority, float Distance) GetAdaptivePriority(Pair pair)
    {
        var (priority, distance) = _nearbyPairs.GetValueOrDefault(pair, (2, float.PositiveInfinity));

        return (HasTopAdaptivePriority(pair) ? -2 : pair.HasVisibilityOverride ? -1 : priority, distance);
    }

    private IEnumerable<Pair> OrderAdaptivePairs(IEnumerable<Pair> pairs)
    {
        var ordered = pairs.Select(pair => (Pair: pair, Key: GetAdaptivePriority(pair), Triangles: pair.AppearanceTriangles))
            .OrderBy(entry => entry.Key).ThenByDescending(entry => _loadedPairs.ContainsKey(entry.Pair));

        if (!_performanceConfig.Current.IncludeTriangleCountInAdaptiveVisibility)
        {
            return ordered.Select(entry => entry.Pair);
        }

        // the three yalm preference is not transitive
        var rankedPairs = ordered.ToArray();
        for (int i = rankedPairs.Length - 2; i >= 0; i--)
        {
            var closerPair = rankedPairs[i];
            int pairIndex = i;
            while (pairIndex + 1 < rankedPairs.Length)
            {
                var fartherPair = rankedPairs[pairIndex + 1];
                if (closerPair.Key.Priority != fartherPair.Key.Priority || !float.IsFinite(fartherPair.Key.Distance) || fartherPair.Key.Distance - closerPair.Key.Distance > 3f
                    || fartherPair.Triangles < 0 || closerPair.Triangles <= fartherPair.Triangles)
                {
                    break;
                }

                rankedPairs[pairIndex++] = fartherPair;
            }
            rankedPairs[pairIndex] = closerPair;
        }

        return rankedPairs.Select(entry => entry.Pair);
    }

    private static long ReclaimableBytes(Pair pair) => pair.HasAppliedUnfilteredAppearance ? Math.Max(0, pair.AppearanceBytes) : 0;

    private HashSet<Pair> SelectAdaptivePairs(Pair[] pairOrder, Pair[] loadedPairs, int limit, long? availableBytes)
    {
        var selectedPairs = loadedPairs.Take(limit).ToHashSet();
        int pairsLoaded = selectedPairs.Count;
        long? available = availableBytes - _reservedBytes + loadedPairs.Skip(pairsLoaded).Sum(ReclaimableBytes);

        int higherRankedLoaded = 0;
        foreach (var pair in pairOrder)
        {
            // only replace lower ranked appearances
            if (_loadedPairs.ContainsKey(pair))
            {
                higherRankedLoaded++;

                continue;
            }

            long bytes = Math.Max(0, pair.AppearanceBytes);
            long? replacementBytesAvailable = available;
            int remainingLoaded = pairsLoaded;
            int remainingCount = selectedPairs.Count;

            while ((remainingCount >= limit || (bytes > 0 && bytes > replacementBytesAvailable)) && remainingLoaded > higherRankedLoaded)
            {
                replacementBytesAvailable += ReclaimableBytes(loadedPairs[--remainingLoaded]);
                remainingCount--;
            }

            if (remainingCount >= limit || (bytes > 0 && bytes > replacementBytesAvailable))
            {
                continue;
            }

            for (int i = remainingLoaded; i < pairsLoaded; i++)
            {
                selectedPairs.Remove(loadedPairs[i]);
            }

            pairsLoaded = remainingLoaded;
            available = replacementBytesAvailable - bytes;
            selectedPairs.Add(pair);
        }

        return selectedPairs;
    }

    private void UpdateAdaptivePairUsage()
    {
        int total = 0;
        int filtered = 0;
        foreach (var pair in _pairManager.EnumerateVisiblePairs())
        {
            if (pair.HasCachedData)
            {
                total++;
                if (pair.IsFilteredByAdaptiveVisibility)
                {
                    filtered++;
                }
            }
        }

        _adaptivePairUsage = $"{filtered} / {total}";
    }

    private async ValueTask UpdateAdaptiveVisibilityAsync()
    {
        long now = Environment.TickCount64;
        var config = _performanceConfig.Current;
        bool active = _isConnected && !_isZoning && config.EnableAdaptivePairVisibility && (config.EnableAdaptivePairVisibilityDuringInstancedContent || !_dalamudUtilService.IsInInstancedContent);
        if (active != AdaptiveEnabled)
        {
            lock (_applyDataLock)
            {
                ResetAdaptiveVisibility();
                _adaptiveEnabled = active;
                if (!active && _isConnected && !_isZoning)
                {
                    foreach (var pair in _pairManager.EnumerateVisiblePairs())
                    {
                        if (pair.IsFilteredByAdaptiveVisibility || _runningApplyDataTasks.Contains(pair))
                        {
                            QueueAppearanceReapply(pair);
                        }
                    }
                }
            }
        }

        if ((active || _statsRequested) && now >= _nextReading && _reading == null)
        {
            if (_statsRequested)
            {
                _statsRequested = false;
                UpdateAdaptivePairUsage();
            }

            lock (_applyDataLock)
            {
                if (active != AdaptiveEnabled)
                {
                    return;
                }

                _nextReading = now + 1000;
                _reading = _monitor.GetSystemDataAsync(_applicationStopping);
            }
        }

        bool fresh = false;
        if (_reading is { } reading && (reading.IsCompleted || active && _nextSelection == 0 && DeviceStats == null))
        {
            try
            {
                var usage = await reading.ConfigureAwait(false);
                lock (_applyDataLock)
                {
                    if (_reading != reading || active && !_performanceConfig.Current.EnableAdaptivePairVisibility)
                    {
                        return;
                    }

                    if (usage != null)
                    {
                        _deviceStats = usage;
                        fresh = true;
                    }
                }
            }
            finally
            {
                _reading = null;
            }
        }

        if (!active)
        {
            if (_nearbyPairs.Count > 0)
            {
                _nearbyPairs.Clear();
            }

            return;
        }

        if (fresh || _nextSelection == 0)
        {
            lock (_applyDataLock)
            {
                if (!AdaptiveEnabled)
                {
                    return;
                }

                long? available = DeviceStats is { } stats ? PlayerPerformanceService.GetAvailableBytes(stats, config) : null;
                _waitingForCapacity &= available == _availableBytes;
                _availableBytes = available;

                if (_loadedPairs.Count == 0 && now < _nextSelection && !_refillSlots)
                {
                    return;
                }

                if (fresh && _reservedBytes > 0)
                {
                    foreach (var (pair, bytes) in _loadedPairs)
                    {
                        if (bytes > 0 && !_runningApplyDataTasks.Contains(pair))
                        {
                            _waitingForCapacity = false;
                            _reservedBytes -= bytes;
                            _loadedPairs[pair] = 0;
                        }
                    }
                }
            }
        }

        bool pressure = _availableBytes < 0;
        bool due = now >= _nextSelection;
        if (!due && !_refillSlots && !(fresh && pressure) || DeferringDataApplications || _dalamudUtilService.IsSyncPausedByDuty || _dalamudUtilService.IsSyncPausedByPvP)
        {
            return;
        }

        if (due || _refillSlots)
        {
            if (due)
            {
                _nextSelection = now + Math.Clamp(config.PairVisibilityUpdateFrequencySeconds, 15, 120) * 1000L;
            }

            await SelectVisibleAppearancesAsync(pressure).ConfigureAwait(false);
        }

        if (pressure)
        {
            await CheckMemoryPressureAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask CheckMemoryPressureAsync()
    {
        Pair[] loaded;
        lock (_applyDataLock)
        {
            if (_runningApplyDataTasks.Count >= _maxConcurrentApplyData)
            {
                return;
            }

            loaded = _loadedPairs.Keys.Where(pair => pair.HasAppliedUnfilteredAppearance && pair.CanChangeAppearance && !BypassAdaptiveFiltering(pair)).ToArray();
        }

        if (loaded.Length == 0)
        {
            return;
        }

        if (loaded.Length > 1)
        {
            await UpdatePrioritiesAsync(loaded).ConfigureAwait(false);
        }

        lock (_applyDataLock)
        {
            int slots = _maxConcurrentApplyData - _runningApplyDataTasks.Count;
            if (!AdaptiveEnabled || slots <= 0 || _availableBytes is not long available || available >= 0)
            {
                return;
            }

            // shared and system memory report pressure without a measured deficit
            if (available == -1)
            {
                slots = 1;
            }

            foreach (var pair in OrderAdaptivePairs(loaded).Reverse())
            {
                if (!IsReady(pair) || !_loadedPairs.ContainsKey(pair) || !pair.HasCachedData || !pair.CanFilterAppearance || BypassAdaptiveFiltering(pair) 
                    || _queuedData.ContainsKey(pair) || _pendingReapplies.ContainsKey(pair))
                {
                    continue;
                }

                // estimate the batch here and recheck actual memory when each application runs
                QueueAppearanceReapply(pair);
                available += ReclaimableBytes(pair);
                if (--slots == 0 || available >= 0)
                {
                    break;
                }
            }
        }
    }

    private async ValueTask SelectVisibleAppearancesAsync(bool pressure)
    {
        var pairs = _pairManager.EnumerateVisiblePairs().Where(p => p.CanChangeAppearance && p.HasCachedData && (!p.IsAppearanceFiltered || p.IsFilteredByAdaptiveVisibility)).ToArray();
        if (!pressure)
        {
            await UpdatePrioritiesAsync(pairs).ConfigureAwait(false);
        }

        lock (_applyDataLock)
        {
            if (!AdaptiveEnabled)
            {
                return;
            }

            bool refill = _refillSlots;
            _refillSlots = false;
            ClearAdaptiveRequests();
            int limit = PairLimit;
            List<Pair> candidates = [];
            foreach (var pair in pairs)
            {
                if (pair.HasAppliedUnfilteredAppearance)
                {
                    _loadedPairs.TryAdd(pair, 0);
                }

                if (BypassAdaptiveFiltering(pair))
                {
                    limit--;
                    if (pair.IsFilteredByAdaptiveVisibility)
                    {
                        QueueAppearanceReapply(pair);
                    }
                }
                // a freshly filtered pair can wait out its cooldown in the queue
                else if (!pressure && (_loadedPairs.ContainsKey(pair) || IsReady(pair) || refill && pair.IsFilteredByAdaptiveVisibility && pair.IsModelReady))
                {
                    candidates.Add(pair);
                }
            }

            if (pressure || (candidates.Count <= limit && candidates.All(_loadedPairs.ContainsKey)))
            {
                return;
            }

            var ranked = OrderAdaptivePairs(candidates).ToArray();
            var loaded = ranked.Where(_loadedPairs.ContainsKey).ToArray();
            var selected = SelectAdaptivePairs(ranked, loaded, Math.Max(0, limit), _availableBytes);
            foreach (var pair in ranked)
            {
                bool load = selected.Contains(pair);
                if (load != _loadedPairs.ContainsKey(pair))
                {
                    _pendingReapplies.TryAdd(pair, (false, load ? AppearanceLoadMode.AdaptiveRestore : AppearanceLoadMode.AdaptiveFilter));
                }
            }
        }
    }
}