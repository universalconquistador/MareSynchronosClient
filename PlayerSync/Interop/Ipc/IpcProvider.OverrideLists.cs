using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.Services.Configuration;
using MareSynchronos.Services.Mediator;

namespace MareSynchronos.Interop.Ipc;

public partial class IpcProvider
{
    private void RegisterOverrideListIpcs()
    {
        foreach (var list in Enum.GetValues<PairOverrideList>())
        {
            var getUids = _pi.GetIpcProvider<Task<List<(string uid, string? name)>?>>($"PlayerSync.GetUidsFromOverrideList{list}");
            getUids.RegisterFunc(() => Task.Run(() => GetOverrideUids(list)));
            _unregisterIpcs.Add(getUids.UnregisterFunc);

            var removeUid = _pi.GetIpcProvider<string, Task<bool>>($"PlayerSync.RemoveUidFromOverrideList{list}");
            removeUid.RegisterFunc(uid => ChangeOverrideByUid(list, uid, add: false));
            _unregisterIpcs.Add(removeUid.UnregisterFunc);

            var addUid = _pi.GetIpcProvider<string, Task<bool>>($"PlayerSync.AddUidToOverrideList{list}");
            addUid.RegisterFunc(uid => ChangeOverrideByUid(list, uid, add: true));
            _unregisterIpcs.Add(addUid.UnregisterFunc);

            var addByName = _pi.GetIpcProvider<string, string?, Task<bool>>($"PlayerSync.AddPlayerNameToOverrideList{list}");
            addByName.RegisterFunc((name, world) => RunForPlayerByName(name, world, uid => ChangeOverrideByUid(list, uid, add: true)));
            _unregisterIpcs.Add(addByName.UnregisterFunc);

            var addByIndex = _pi.GetIpcProvider<int, Task<bool>>($"PlayerSync.AddPlayerByObjectTableIndexToOverrideList{list}");
            addByIndex.RegisterFunc(index => ChangeOverrideByUid(list, GetPlayerUidByIndex(index), add: true));
            _unregisterIpcs.Add(addByIndex.UnregisterFunc);
        }
    }

    private List<(string uid, string? name)>? GetOverrideUids(PairOverrideList list)
    {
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
            ?? _apiController.BlockedPairs.Pairs?.FirstOrDefault(pair => string.Equals(pair.User.UID, value, StringComparison.OrdinalIgnoreCase) || string.Equals(pair.User.Alias, value, StringComparison.OrdinalIgnoreCase))?.User;
    }

    private Task<bool> ChangeOverrideByUid(PairOverrideList list, string? uid, bool add)
    {
        if (!_apiController.IsConnected || string.IsNullOrWhiteSpace(uid))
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