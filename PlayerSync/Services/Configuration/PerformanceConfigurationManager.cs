using MareSynchronos.API.Data;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services.Mediator;
using PlayerSync.Api;

namespace MareSynchronos.Services.Configuration;

public class PerformanceConfigurationManager
{
    public static IReadOnlyList<(PairOverrideList List, string Label)> OverrideMenuItems { get; } =
    [
        (PairOverrideList.PairVisibility, "Pair Visibility"),
        (PairOverrideList.ModFiltering, "Mod Filtering"),
        (PairOverrideList.AutoTextureCompression, "Auto Compression"),
        (PairOverrideList.AutoThresholdPausing, "Auto Threshold Pausing"),
        (PairOverrideList.AutoHeightPausing, "Auto Height Pausing")
    ];

    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly MareMediator _mediator;
    private readonly Lazy<PairManager> _pairManager;
    private readonly Lock _overrideLock = new();

    public PerformanceConfigurationManager(ServerConfigurationManager serverConfigurationManager, MareMediator mediator, Lazy<PairManager> pairManager)
    {
        _serverConfigurationManager = serverConfigurationManager;
        _mediator = mediator;
        _pairManager = pairManager;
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

    public void AddOverrideFromMenu(PairOverrideList list, Pair pair) => ChangeOverride(list, pair.UserData, add: true);

    public bool ChangeOverride(PairOverrideList list, UserData user, bool add, bool reapply = true)
    {
        if (user.UID == null || (add && string.IsNullOrWhiteSpace(user.UID)))
        {
            return false;
        }

        var pair = user.UID.Length > 0 ? _pairManager.Value.GetPairByAliasOrUID(user.UID) : null;
        user = pair?.UserData ?? user;

        var notes = _serverConfigurationManager.CurrentNotesStorage();
        lock (_overrideLock)
        {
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
        }

        if (list == PairOverrideList.PairVisibility)
        {
            if (add && pair?.IsTemporarilyFiltered == true)
            {
                pair.SetTemporaryAppearanceFilter(null);
            }
            else if (reapply && pair != null && notes.IpcPairFilters.GetValueOrDefault(user.UID) == PairFilterType.Adaptive)
            {
                pair.ReapplyCachedData();
            }

            _mediator.Publish(new VisibilityOverridesChangedMessage());
        }
        else if (reapply)
        {
            pair?.ReapplyCachedData(forced: list == PairOverrideList.AutoTextureCompression);
        }

        return true;
    }
}