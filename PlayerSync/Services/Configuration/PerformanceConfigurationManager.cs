using MareSynchronos.API.Data;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Configurations;

namespace MareSynchronos.Services.Configuration;

public class PerformanceConfigurationManager
{
    private readonly PlayerPerformanceConfigService _configService;
    private readonly Lock _overrideLock = new();

    public PerformanceConfigurationManager(PlayerPerformanceConfigService configService)
    {
        _configService = configService;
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

    public bool AddVisibilityOverride(string uid)
    {
        uid = uid.Trim();
        lock (_overrideLock)
        {
            var config = _configService.Current;
            if (uid.Length == 0 || config.UIDsToOverrideVisibility.Contains(uid, StringComparer.Ordinal))
            {
                return false;
            }

            config.UIDsToOverrideVisibility = [.. config.UIDsToOverrideVisibility, uid];
            _configService.Save();

            return true;
        }
    }

    public bool AddThresholdOverride(string uid)
    {
        uid = uid.Trim();
        lock (_overrideLock)
        {
            var config = _configService.Current;
            if (uid.Length == 0 || config.UIDsToIgnore.Contains(uid, StringComparer.Ordinal))
            {
                return false;
            }

            config.UIDsToIgnore = [.. config.UIDsToIgnore, uid];
            _configService.Save();

            return true;
        }
    }

    public bool RemoveVisibilityOverride(string uid)
    {
        lock (_overrideLock)
        {
            var config = _configService.Current;
            var overrides = config.UIDsToOverrideVisibility;
            int index = Array.IndexOf(overrides, uid);
            if (index < 0)
            {
                return false;
            }

            config.UIDsToOverrideVisibility = [.. overrides.AsSpan(0, index), .. overrides.AsSpan(index + 1)];
            _configService.Save();

            return true;
        }
    }
}