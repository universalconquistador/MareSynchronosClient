using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services.Mediator;
using PlayerSync.Api;

namespace MareSynchronos.Services.Configuration;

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
        foreach (var entry in GetOverrideUids(notes, list))
        {
            var uid = entry?.Trim() ?? string.Empty;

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
        for (int i = 0; i < overrides.Count; i++)
        {
            if (MatchesOverride(overrides[i], user))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesOverride(string? entry, UserData user)
    {
        var uid = entry.AsSpan().Trim();

        return uid.Equals(user.UID, StringComparison.OrdinalIgnoreCase) || (!string.IsNullOrEmpty(user.Alias) && uid.Equals(user.Alias, StringComparison.OrdinalIgnoreCase));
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
        => ChangeOverride(list, user, add, out _, reapplyModFilter);

    public bool ChangeOverride(PairOverrideList list, UserData user, bool add, out Pair? pair, bool reapplyModFilter = true)
    {
        pair = null;
        // Blank entries from hand-edited settings must remain selectable for removal.
        if (user.UID == null || (add && string.IsNullOrWhiteSpace(user.UID)))
        {
            return false;
        }

        if (user.UID.Length > 0)
        {
            pair = _pairManager.Value.GetPairByAliasOrUID(user.UID);
        }

        user = pair?.UserData ?? user;

        lock (_overrideLock)
        {
            var notes = _serverConfigurationManager.CurrentNotesStorage();
            var current = GetOverrideUids(notes, list);
            if (HasOverride(current, user) == add)
            {
                return false;
            }

            List<string> updated = add ? [.. current, user.UID] : current.Where(uid => !MatchesOverride(uid, user)).ToList();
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
            if (list == PairOverrideList.ModFiltering && reapplyModFilter && user.UID.Length > 0)
            {
                _mediator.Publish(new FilteringSettingChangeMessage(PairUidOrAlias: user.UID));
            }

            return true;
        }
    }
}