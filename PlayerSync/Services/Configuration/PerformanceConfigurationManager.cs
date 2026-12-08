using MareSynchronos.API.Data;
using MareSynchronos.MareConfiguration;

namespace MareSynchronos.Services.Configuration;

internal enum PairOverrideList
{
    PairVisibility,
    ModFiltering,
    AutoTextureCompression,
    AutoThresholdPausing,
    AutoHeightPausing
}

public class PerformanceConfigurationManager
{
    private readonly PlayerPerformanceConfigService _configService;
    private readonly MareConfigService _mareConfigService;
    private readonly Lock _overrideLock = new();

    public PerformanceConfigurationManager(PlayerPerformanceConfigService configService, MareConfigService mareConfigService)
    {
        _configService = configService;
        _mareConfigService = mareConfigService;
    }

    public bool IsAdaptiveVisibilityEnabled(bool isInInstancedContent)
    {
        var config = _configService.Current;

        return config.EnableAdaptivePairVisibility && (config.EnableAdaptivePairVisibilityDuringInstancedContent || !isInInstancedContent);
    }

    public (int Dedicated, int Shared, int AvailableRam) GetAdaptiveMemoryPercentages()
    {
        var config = _configService.Current;

        return (Math.Clamp(config.MaxPairLoadingVramPercent, 1, 100), Math.Clamp(config.MaxPairLoadingSharedMemoryPercent ?? 0, 0, 100), Math.Clamp(config.MinPairLoadingFreeMemoryPercent ?? 10, 0, 100));
    }

    public bool BypassAdaptiveFiltering(UserData user, bool isDirectPair)
    {
        return (isDirectPair && !_configService.Current.ApplyAdaptiveFilteringToDirectPairs) || HasVisibilityOverride(user);
    }

    public bool HasVisibilityOverride(UserData user)
    {
        var overrides = _configService.Current.UIDsToOverrideVisibility;

        return overrides.Contains(user.UID, StringComparer.Ordinal) || (user.Alias != null && overrides.Contains(user.Alias, StringComparer.Ordinal));
    }

    public bool AddVisibilityOverride(string uid) => ChangeOverride(PairOverrideList.PairVisibility, new(uid.Trim()), add: true);

    public bool AddThresholdOverride(string uid) => ChangeOverride(PairOverrideList.AutoThresholdPausing, new(uid.Trim()), add: true);

    public bool RemoveVisibilityOverride(string uid) => ChangeOverride(PairOverrideList.PairVisibility, new(uid), add: false);

    internal IReadOnlyList<string> GetOverrides(PairOverrideList list) => list switch
    {
        PairOverrideList.PairVisibility => _configService.Current.UIDsToOverrideVisibility,
        PairOverrideList.ModFiltering => _mareConfigService.Current.UIDsToOverrideFilter,
        PairOverrideList.AutoTextureCompression => _configService.Current.UIDsToOverride,
        PairOverrideList.AutoThresholdPausing => _configService.Current.UIDsToIgnore,
        PairOverrideList.AutoHeightPausing => _configService.Current.UIDsToIgnoreForHeightPausing,
        _ => throw new ArgumentOutOfRangeException(nameof(list))
    };

    internal bool ChangeOverride(PairOverrideList list, UserData user, bool add)
    {
        if (string.IsNullOrWhiteSpace(user.UID))
        {
            return false;
        }

        var comparison = list == PairOverrideList.ModFiltering ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool Matches(string entry) => string.Equals(entry, user.UID, comparison) || (user.Alias != null && string.Equals(entry, user.Alias, comparison));

        lock (_overrideLock)
        {
            var current = GetOverrides(list);
            if (current.Any(Matches) == add)
            {
                return false;
            }

            List<string> updated = add ? [.. current, user.UID] : current.Where(entry => !Matches(entry)).ToList();
            var config = _configService.Current;
            switch (list)
            {
                case PairOverrideList.PairVisibility:
                    config.UIDsToOverrideVisibility = updated.ToArray();
                    break;
                case PairOverrideList.ModFiltering:
                    _mareConfigService.Current.UIDsToOverrideFilter = updated;
                    break;
                case PairOverrideList.AutoTextureCompression:
                    config.UIDsToOverride = updated;
                    break;
                case PairOverrideList.AutoThresholdPausing:
                    config.UIDsToIgnore = updated;
                    break;
                case PairOverrideList.AutoHeightPausing:
                    config.UIDsToIgnoreForHeightPausing = updated;
                    break;
            }

            if (list == PairOverrideList.ModFiltering)
            {
                _mareConfigService.Save();
            }
            else
            {
                _configService.Save();
            }

            return true;
        }
    }
}