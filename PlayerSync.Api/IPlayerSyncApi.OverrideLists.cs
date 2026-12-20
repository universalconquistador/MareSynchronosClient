namespace PlayerSync.Api;

public partial interface IPlayerSyncApi
{
    /// <summary>Gets locally saved UIDs or aliases and optional display names. Returns null for an invalid list.</summary>
    Task<List<(string uid, string? name)>?> GetUidsFromOverrideList(PairOverrideList list);

    /// <summary>Removes a locally saved UID or alias.</summary>
    Task<bool> RemoveUidFromOverrideList(PairOverrideList list, string uid);

    /// <summary>Adds a UID or alias to the local override list. Known pair aliases are saved as UIDs.</summary>
    Task<bool> AddUidToOverrideList(PairOverrideList list, string uid);

    /// <summary>Adds an online pair by unique player name and optional home world. Requires being logged in to the game.</summary>
    Task<bool> AddPlayerNameToOverrideList(PairOverrideList list, string name, string? world = null);

    /// <summary>Adds an online pair by object table index. Requires being logged in to the game. Call on the framework thread in the same frame.</summary>
    Task<bool> AddPlayerByObjectTableIndexToOverrideList(PairOverrideList list, int index);
}