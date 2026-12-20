namespace PlayerSync.Api;

public partial interface IPlayerSyncApi
{
    /// <summary>Gets the blocked UIDs and their optional reasons, or null when disconnected.</summary>
    List<(string uid, string? reason)>? GetBlocklistUids();

    /// <summary>Blocks the given UID. The optional reason is limited to 100 characters.</summary>
    Task<bool> AddToBlocklistByUid(string uid, string? reason = null);

    /// <summary>Blocks a player by object table index. Call on the framework thread in the same frame.</summary>
    Task<bool> AddToBlocklistByObjectTableIndex(int index, string? reason = null);

    /// <summary>Blocks a uniquely identifiable player in the object table, optionally specifying their home world.</summary>
    Task<bool> AddToBlocklistByPlayerName(string name, string? world = null, string? reason = null);

    /// <summary>Removes the given UID from the blocklist.</summary>
    Task<bool> RemoveFromBlocklistByUid(string uid);
}