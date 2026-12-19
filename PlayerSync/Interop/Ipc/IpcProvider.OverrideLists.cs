using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.Services.Mediator;
using PlayerSync.Api;

namespace MareSynchronos.Interop.Ipc;

public partial class IpcProvider
{
    private void RegisterOverrideListIpcs()
    {
        var getUids = _pi.GetIpcProvider<PairOverrideList, Task<List<(string uid, string? name)>?>>($"PlayerSync.{nameof(IPlayerSyncApi.GetUidsFromOverrideList)}");
        getUids.RegisterFunc(list => Task.Run(() => GetOverrideUids(list)));
        _unregisterIpcs.Add(getUids.UnregisterFunc);

        var removeUid = _pi.GetIpcProvider<PairOverrideList, string, Task<bool>>($"PlayerSync.{nameof(IPlayerSyncApi.RemoveUidFromOverrideList)}");
        removeUid.RegisterFunc((list, uid) => ChangeOverrideByUid(list, uid, add: false));
        _unregisterIpcs.Add(removeUid.UnregisterFunc);

        var addUid = _pi.GetIpcProvider<PairOverrideList, string, Task<bool>>($"PlayerSync.{nameof(IPlayerSyncApi.AddUidToOverrideList)}");
        addUid.RegisterFunc((list, uid) => ChangeOverrideByUid(list, uid, add: true));
        _unregisterIpcs.Add(addUid.UnregisterFunc);

        var addByName = _pi.GetIpcProvider<PairOverrideList, string, string?, Task<bool>>($"PlayerSync.{nameof(IPlayerSyncApi.AddPlayerNameToOverrideList)}");
        addByName.RegisterFunc((list, name, world) => RunForPlayerByName(name, world, uid => ChangeOverrideByUid(list, uid, add: true)));
        _unregisterIpcs.Add(addByName.UnregisterFunc);

        var addByIndex = _pi.GetIpcProvider<PairOverrideList, int, Task<bool>>($"PlayerSync.{nameof(IPlayerSyncApi.AddPlayerByObjectTableIndexToOverrideList)}");
        addByIndex.RegisterFunc((list, index) => ChangeOverrideByUid(list, GetPlayerUidByIndex(index), add: true));
        _unregisterIpcs.Add(addByIndex.UnregisterFunc);
    }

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
            ?? _apiController.BlockedPairs.Pairs?.FirstOrDefault(pair => string.Equals(pair.User.UID, value, StringComparison.OrdinalIgnoreCase) || string.Equals(pair.User.Alias, value, StringComparison.OrdinalIgnoreCase))?.User;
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