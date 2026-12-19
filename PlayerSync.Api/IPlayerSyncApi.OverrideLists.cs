namespace PlayerSync.Api;

public partial interface IPlayerSyncApi
{
    /// <summary>Gets UIDs and optional display names, or null if the list or a UID cannot be resolved.</summary>
    Task<List<(string uid, string? name)>?> GetUidsFromOverrideList(PairOverrideList list);

    /// <summary>Removes a UID from the selected override list.</summary>
    Task<bool> RemoveUidFromOverrideList(PairOverrideList list, string uid);

    /// <summary>Adds a UID to the selected override list.</summary>
    Task<bool> AddUidToOverrideList(PairOverrideList list, string uid);

    /// <summary>Adds a uniquely identifiable player, optionally specifying their home world.</summary>
    Task<bool> AddPlayerNameToOverrideList(PairOverrideList list, string name, string? world = null);

    /// <summary>Adds a player by object table index. Call on the framework thread in the same frame.</summary>
    Task<bool> AddPlayerByObjectTableIndexToOverrideList(PairOverrideList list, int index);
}
