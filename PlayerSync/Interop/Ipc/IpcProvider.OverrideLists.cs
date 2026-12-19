using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.Services.Mediator;
using PlayerSync.Api;

namespace MareSynchronos.Interop.Ipc;

public partial class IpcProvider
{
    public Task<List<(string uid, string? name)>?> GetUidsFromOverrideList(PairOverrideList list) => Task.Run(() => GetOverrideUids(list));

    public Task<bool> RemoveUidFromOverrideList(PairOverrideList list, string uid) => ChangeOverrideByUid(list, uid, add: false);

    public Task<bool> AddUidToOverrideList(PairOverrideList list, string uid) => ChangeOverrideByUid(list, uid, add: true);

    public Task<bool> AddPlayerNameToOverrideList(PairOverrideList list, string name, string? world = null) => RunForPlayerByName(name, world, uid => ChangeOverrideByUid(list, uid, add: true));

    public Task<bool> AddPlayerByObjectTableIndexToOverrideList(PairOverrideList list, int index) => ChangeOverrideByUid(list, GetPlayerUidByIndex(index), add: true);

    private List<(string uid, string? name)>? GetOverrideUids(PairOverrideList list)
    {
        if (!Enum.IsDefined(list))
        {
            return null;
        }

        var uids = new List<(string uid, string? name)>();
        foreach (var entry in _performanceConfigurationManager.GetOverrides(list))
        {
            var user = ResolveOverrideUser(entry.UID);
            if (user == null)
            {
                return null;
            }

            uids.Add((user.UID, entry.Name));
        }

        return uids.DistinctBy(entry => entry.uid, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private UserData? ResolveOverrideUser(string? uidOrAlias)
    {
        if (!_apiController.IsConnected || string.IsNullOrWhiteSpace(uidOrAlias))
        {
            return null;
        }

        var value = uidOrAlias.Trim();

        return _pairManager.GetPairByAliasOrUID(value)?.UserData
            ?? _apiController.BlockedPairs.Pairs?.FirstOrDefault(pair => string.Equals(pair.User.UID, value, StringComparison.OrdinalIgnoreCase) 
            || string.Equals(pair.User.Alias, value, StringComparison.OrdinalIgnoreCase))?.User;
    }

    private Task<bool> ChangeOverrideByUid(PairOverrideList list, string? uid, bool add)
    {
        if (!Enum.IsDefined(list) || !_apiController.IsConnected || string.IsNullOrWhiteSpace(uid))
        {
            return Task.FromResult(false);
        }

        return Task.Run(() => ChangeOverride(list, ResolveOverrideUser(uid), add));
    }

    private bool ChangeOverride(PairOverrideList list, UserData? user, bool add)
    {
        if (user == null || !_performanceConfigurationManager.ChangeOverride(list, user, add))
        {
            return false;
        }

        if (list == PairOverrideList.PairVisibility)
        {
            Mediator.Publish(new AdaptiveVisibilityChangedMessage());
        }
        else if (list != PairOverrideList.ModFiltering && _pairManager.TryGetPairByUserData(user, out var pair) && pair is { IsVisible: true, IsOnline: true, IsPaused: false } && !pair.UserPair.OtherPermissions.IsPaused())
        {
            Mediator.Publish(new CyclePauseMessage(user));
        }

        return true;
    }
}