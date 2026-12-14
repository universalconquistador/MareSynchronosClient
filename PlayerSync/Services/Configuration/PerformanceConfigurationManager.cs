using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.MareConfiguration;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services.Mediator;

namespace MareSynchronos.Services.Configuration;

public enum PairOverrideList
{
    PairVisibility,
    ModFiltering,
    AutoTextureCompression,
    AutoThresholdPausing,
    AutoHeightPausing
}

public class PerformanceConfigurationManager
{
    public static IReadOnlyList<(PairOverrideList List, string Label)> OverrideMenuItems { get; } =
    [
        (PairOverrideList.PairVisibility, "Override Visibility"),
        (PairOverrideList.ModFiltering, "Mod Filtering"),
        (PairOverrideList.AutoTextureCompression, "Auto Compression"),
        (PairOverrideList.AutoThresholdPausing, "Auto Threshold Pausing"),
        (PairOverrideList.AutoHeightPausing, "Auto Height Pausing")
    ];

    private readonly PlayerPerformanceConfigService _configService;
    private readonly MareConfigService _mareConfigService;
    private readonly MareMediator _mediator;
    private readonly Lock _overrideLock = new();

    public PerformanceConfigurationManager(PlayerPerformanceConfigService configService, MareConfigService mareConfigService, MareMediator mediator)
    {
        _configService = configService;
        _mareConfigService = mareConfigService;
        _mediator = mediator;
    }

    public bool IsDjSound(ReadOnlySpan<char> gamePath)
    {
        var name = Path.GetFileName(gamePath);
        if (!name.EndsWith(".scd", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (name.StartsWith("bpm", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var file in _configService.Current.AdditionalDjSoundFiles)
        {
            if (name.Equals(file, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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
        return (isDirectPair && !_configService.Current.ApplyAdaptiveFilteringToDirectPairs) || HasOverride(PairOverrideList.PairVisibility, user);
    }

    public IReadOnlyList<string> GetOverrides(PairOverrideList list) => list switch
    {
        PairOverrideList.PairVisibility => _configService.Current.UIDsToOverrideVisibility,
        PairOverrideList.ModFiltering => _mareConfigService.Current.UIDsToOverrideFilter,
        PairOverrideList.AutoTextureCompression => _configService.Current.UIDsToOverride,
        PairOverrideList.AutoThresholdPausing => _configService.Current.UIDsToIgnore,
        PairOverrideList.AutoHeightPausing => _configService.Current.UIDsToIgnoreForHeightPausing,
        _ => throw new ArgumentOutOfRangeException(nameof(list))
    };

    public bool HasOverride(PairOverrideList list, UserData user)
    {
        var overrides = GetOverrides(list);

        return overrides.Contains(user.UID, StringComparer.OrdinalIgnoreCase) || (user.Alias != null && overrides.Contains(user.Alias, StringComparer.OrdinalIgnoreCase));
    }

    public void AddOverrideFromMenu(PairOverrideList list, Pair pair)
    {
        var user = pair.UserData;
        if (!ChangeOverride(list, user, add: true))
        {
            return;
        }

        if (list == PairOverrideList.PairVisibility)
        {
            _mediator.Publish(new AdaptiveVisibilityChangedMessage());
        }
        else if (list != PairOverrideList.ModFiltering && pair is { IsVisible: true, IsOnline: true, IsPaused: false } && !pair.UserPair.OtherPermissions.IsPaused())
        {
            _mediator.Publish(new CyclePauseMessage(user));
        }
    }

    public bool ChangeOverride(PairOverrideList list, UserData user, bool add)
    {
        if (string.IsNullOrWhiteSpace(user.UID))
        {
            return false;
        }

        bool Matches(string entry) => StringComparer.OrdinalIgnoreCase.Equals(entry, user.UID) || (user.Alias != null && StringComparer.OrdinalIgnoreCase.Equals(entry, user.Alias));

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
                _mediator.Publish(new FilteringSettingChangeMessage(PairUidOrAlias: user.UID));
            }
            else
            {
                _configService.Save();
            }

            return true;
        }
    }
}