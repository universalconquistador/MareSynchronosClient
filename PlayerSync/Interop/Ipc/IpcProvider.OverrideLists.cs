using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.Services.Configuration;
using MareSynchronos.Services.Mediator;

namespace MareSynchronos.Interop.Ipc;

public partial class IpcProvider
{
    private readonly List<Action> _unregisterOverrideListIpcs = [];

    private void RegisterOverrideListIpcs()
    {
        foreach (var list in Enum.GetValues<PairOverrideList>())
        {
            var getUids = _pi.GetIpcProvider<Task<List<(string uid, string? name)>?>>($"PlayerSync.GetUidsFromOverrideList{list}");
            getUids.RegisterFunc(() => _dalamudUtil.RunOnFrameworkThread(() => GetOverrideUids(list)));
            _unregisterOverrideListIpcs.Add(getUids.UnregisterFunc);

            var removeUid = _pi.GetIpcProvider<string, Task<bool>>($"PlayerSync.RemoveUidFromOverrideList{list}");
            removeUid.RegisterFunc(uid => _dalamudUtil.RunOnFrameworkThread(() => ChangeOverride(list, ResolveOverrideUser(uid), add: false)));
            _unregisterOverrideListIpcs.Add(removeUid.UnregisterFunc);

            var addUid = _pi.GetIpcProvider<string, Task<bool>>($"PlayerSync.AddUidToOverrideList{list}");
            addUid.RegisterFunc(uid => _dalamudUtil.RunOnFrameworkThread(() => ChangeOverride(list, ResolveOverrideUser(uid), add: true)));
            _unregisterOverrideListIpcs.Add(addUid.UnregisterFunc);

            var addByName = _pi.GetIpcProvider<string, string?, Task<bool>>($"PlayerSync.AddPlayerNameToOverrideList{list}");
            addByName.RegisterFunc((name, world) => _dalamudUtil.RunOnFrameworkThread(() => AddNameToOverrideList(list, name, world)));
            _unregisterOverrideListIpcs.Add(addByName.UnregisterFunc);

            var addByIndex = _pi.GetIpcProvider<int, Task<bool>>($"PlayerSync.AddPlayerByObjectTableIndexToOverrideList{list}");
            addByIndex.RegisterFunc(index => Task.FromResult(AddIndexToOverrideList(list, index)));
            _unregisterOverrideListIpcs.Add(addByIndex.UnregisterFunc);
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
            ?? _apiController.BlockedPairs.Pairs?.FirstOrDefault(pair => string.Equals(pair.User.UID, value, StringComparison.OrdinalIgnoreCase)
                || string.Equals(pair.User.Alias, value, StringComparison.OrdinalIgnoreCase))?.User;
    }

    private bool AddNameToOverrideList(PairOverrideList list, string playerName, string? world)
    {
        if (!_apiController.IsConnected || string.IsNullOrWhiteSpace(playerName))
        {
            return false;
        }

        var player = _dalamudUtil.FindUniquePlayerByNameOnFramework(playerName.Trim(), world?.Trim());

        return ChangeOverride(list, GetPlayerUserData(player), add: true);
    }

    private bool AddIndexToOverrideList(PairOverrideList list, int index)
    {
        if (!_dalamudUtil.IsOnFrameworkThread || !_apiController.IsConnected || _dalamudUtil.IsZoning)
        {
            return false;
        }

        return ChangeOverride(list, GetPlayerUserData(_dalamudUtil.GetCharacterFromObjectTableByIndex(index)), add: true);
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
        else if (list != PairOverrideList.ModFiltering && _pairManager.GetPairByUID(user.UID) is { IsVisible: true, IsOnline: true, IsPaused: false } pair && !pair.UserPair.OtherPermissions.IsPaused())
        {
            Mediator.Publish(new CyclePauseMessage(user));
        }

        return true;
    }
}