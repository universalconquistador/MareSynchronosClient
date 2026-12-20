using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services.Configuration;
using PlayerSync.Api;

namespace MareSynchronos.Interop.Ipc;

public partial class IpcProvider
{
    public Task<bool> FilterPairAppearanceByObjectTableIndex(int index, PairFilterType type) => FilterPairAppearanceByUid(GetPlayerUidByIndex(index), type);

    public Task<bool> FilterPairAppearanceByPlayerName(string name, string? world, PairFilterType type) => RunForPlayerByName(name, world, uid => FilterPairAppearanceByUid(uid, type));

    public List<(string uid, string ident, PairFilterType filterType)>? GetFilteredPairData()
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
            var type = reasons.HasFlag(AppearanceFilterReason.ModFiltering) ? PairFilterType.ModFiltering : PairFilterType.Adaptive;
            filtered.Add((pair.UserData.UID, ident, type));
        }

        return filtered;
    }

    public Task<bool> FilterPairAppearanceByUid(string? uid, PairFilterType type)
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
            || type == PairFilterType.Adaptive && _performanceConfigurationManager.HasOverride(PairOverrideList.PairVisibility, pair.UserData))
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