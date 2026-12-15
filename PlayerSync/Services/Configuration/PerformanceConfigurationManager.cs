using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Models;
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
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly MareMediator _mediator;
    private readonly Lazy<PairManager> _pairManager;
    private readonly Lock _overrideLock = new();

    public PerformanceConfigurationManager(PlayerPerformanceConfigService configService, ServerConfigurationManager serverConfigurationManager, MareMediator mediator, Lazy<PairManager> pairManager)
    {
        _configService = configService;
        _serverConfigurationManager = serverConfigurationManager;
        _mediator = mediator;
        _pairManager = pairManager;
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

    public IEnumerable<(string UID, string? Name)> GetOverrides(PairOverrideList list)
    {
        var notes = _serverConfigurationManager.CurrentNotesStorage();
        foreach (var uid in GetOverrideUids(notes, list))
        {
            yield return (uid, notes.OverrideDisplayNames.GetValueOrDefault(uid));
        }
    }

    private static IReadOnlyList<string> GetOverrideUids(ServerNotesStorage notes, PairOverrideList list) => list switch
    {
        PairOverrideList.PairVisibility => notes.UIDsToOverrideVisibility,
        PairOverrideList.ModFiltering => notes.UIDsToOverrideFilter,
        PairOverrideList.AutoTextureCompression => notes.UIDsToOverride,
        PairOverrideList.AutoThresholdPausing => notes.UIDsToIgnore,
        PairOverrideList.AutoHeightPausing => notes.UIDsToIgnoreForHeightPausing,
        _ => throw new ArgumentOutOfRangeException(nameof(list))
    };

    public bool HasOverride(PairOverrideList list, UserData user) => HasOverride(GetOverrideUids(_serverConfigurationManager.CurrentNotesStorage(), list), user);

    public static bool HasOverride(IReadOnlyList<string> overrides, UserData user)
    {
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

    public bool ChangeOverride(PairOverrideList list, UserData user, bool add, bool reapplyModFilter = true)
    {
        if (string.IsNullOrWhiteSpace(user.UID))
        {
            return false;
        }

        var pair = _pairManager.Value.GetPairByAliasOrUID(user.UID);
        user = pair?.UserData ?? user;

        lock (_overrideLock)
        {
            var notes = _serverConfigurationManager.CurrentNotesStorage();
            var current = GetOverrideUids(notes, list);
            if (HasOverride(current, user) == add)
            {
                return false;
            }

            List<string> updated = add ? [.. current, user.UID] : current.Where(uid => !string.Equals(uid, user.UID, StringComparison.OrdinalIgnoreCase) 
                && !string.Equals(uid, user.Alias, StringComparison.OrdinalIgnoreCase)).ToList();
            switch (list)
            {
                case PairOverrideList.PairVisibility:
                    notes.UIDsToOverrideVisibility = updated;
                    break;
                case PairOverrideList.ModFiltering:
                    notes.UIDsToOverrideFilter = updated;
                    break;
                case PairOverrideList.AutoTextureCompression:
                    notes.UIDsToOverride = updated;
                    break;
                case PairOverrideList.AutoThresholdPausing:
                    notes.UIDsToIgnore = updated;
                    break;
                case PairOverrideList.AutoHeightPausing:
                    notes.UIDsToIgnoreForHeightPausing = updated;
                    break;
            }

            var name = pair?.PlayerName;
            if (add && !string.IsNullOrWhiteSpace(name))
            {
                notes.OverrideDisplayNames[user.UID] = name;
            }
            else if (!add && !Enum.GetValues<PairOverrideList>().Any(other => HasOverride(GetOverrideUids(notes, other), user)))
            {
                notes.OverrideDisplayNames.TryRemove(user.UID, out _);
            }

            _serverConfigurationManager.SaveNotes();
            if (list == PairOverrideList.ModFiltering && reapplyModFilter)
            {
                _mediator.Publish(new FilteringSettingChangeMessage(PairUidOrAlias: user.UID));
            }

            return true;
        }
    }
}