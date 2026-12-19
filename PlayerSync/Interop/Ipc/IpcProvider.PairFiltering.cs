using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services.Configuration;
using PlayerSync.Api;

namespace MareSynchronos.Interop.Ipc;

public partial class IpcProvider
{
    private void RegisterPairFilteringIpcs()
    {
        var getFiltered = _pi.GetIpcProvider<List<(string uid, string ident, PairFilterType filterType)>?>($"PlayerSync.{nameof(IPlayerSyncApi.GetFilteredPairData)}");
        getFiltered.RegisterFunc(GetFilteredPairData);
        _unregisterIpcs.Add(getFiltered.UnregisterFunc);

        var byUid = _pi.GetIpcProvider<string, PairFilterType, Task<bool>>($"PlayerSync.{nameof(IPlayerSyncApi.FilterPairAppearanceByUid)}");
        byUid.RegisterFunc(FilterPairAppearanceByUid);
        _unregisterIpcs.Add(byUid.UnregisterFunc);

        var byIndex = _pi.GetIpcProvider<int, PairFilterType, Task<bool>>($"PlayerSync.{nameof(IPlayerSyncApi.FilterPairAppearanceByObjectTableIndex)}");
        byIndex.RegisterFunc((index, type) => FilterPairAppearanceByUid(GetPlayerUidByIndex(index), type));
        _unregisterIpcs.Add(byIndex.UnregisterFunc);

        var byName = _pi.GetIpcProvider<string, string?, PairFilterType, Task<bool>>($"PlayerSync.{nameof(IPlayerSyncApi.FilterPairAppearanceByPlayerName)}");
        byName.RegisterFunc((name, world, type) => RunForPlayerByName(name, world, uid => FilterPairAppearanceByUid(uid, type)));
        _unregisterIpcs.Add(byName.UnregisterFunc);
    }

    private List<(string uid, string ident, PairFilterType filterType)>? GetFilteredPairData()
    {
        if (!_apiController.IsConnected)
        {
            return null;
        }

        var filtered = new List<(string uid, string ident, PairFilterType filterType)>();
        foreach (var pair in _pairManager.EnumerateOnlinePairs())
        {
            var reasons = pair.AppearanceFilterReasons;
            string ident = pair.HashedCID;
            if (reasons == AppearanceFilterReason.None || string.IsNullOrEmpty(ident))
            {
                continue;
            }

            // Threshold filtering uses the same appearance behavior as APV
            var type = reasons.HasFlag(AppearanceFilterReason.ModFiltering) ? PairFilterType.ModFiltering : PairFilterType.APV;
            filtered.Add((pair.UserData.UID, ident, type));
        }

        return filtered;
    }

    private Task<bool> FilterPairAppearanceByUid(string? uid, PairFilterType type)
    {
        if (!_apiController.IsConnected || string.IsNullOrWhiteSpace(uid))
        {
            return Task.FromResult(false);
        }

        return Task.Run(() => FilterPairAppearance(_pairManager.GetPairByAliasOrUID(uid.Trim()), type));
    }

    private bool FilterPairAppearance(Pair? pair, PairFilterType type)
    {
        if (!_apiController.IsConnected || pair == null || !pair.IsPaired || !Enum.IsDefined(type))
        {
            return false;
        }

        if (type == PairFilterType.ModFiltering && _performanceConfigurationManager.HasOverride(PairOverrideList.ModFiltering, pair.UserData)
            || type == PairFilterType.APV && _performanceConfigurationManager.HasOverride(PairOverrideList.PairVisibility, pair.UserData))
        {
            return false;
        }

        if (!pair.SetIpcFilter(type))
        {
            // An unchanged filter needs no save or reapply
            return pair.IpcFilter == type;
        }

        pair.ReapplyCachedData(forced: true, doAppearanceChecking: true);

        return true;
    }
}