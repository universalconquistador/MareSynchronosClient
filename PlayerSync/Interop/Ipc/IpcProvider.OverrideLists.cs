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

        return _performanceConfigurationManager.GetOverrides(list).ToList();
    }

    private Task<bool> ChangeOverrideByUid(PairOverrideList list, string? uid, bool add)
    {
        if (!Enum.IsDefined(list) || uid == null)
        {
            return Task.FromResult(false);
        }

        return Task.Run(() => _performanceConfigurationManager.ChangeOverride(list, new(uid.Trim()), add));
    }
}
