namespace PlayerSync.Api;

public partial interface IPlayerSyncApi
{
    /// <summary>Gets filtered online pairs and the type of filtering applied, or null when disconnected.</summary>
    List<(string uid, string ident, PairFilterType filterType)>? GetFilteredPairData();

    /// <summary>Sets or clears the IPC appearance filter for a pair by UID.</summary>
    Task<bool> FilterPairAppearanceByUid(string uid, PairFilterType type);

    /// <summary>Sets or clears a filter by object table index. Call on the framework thread in the same frame.</summary>
    Task<bool> FilterPairAppearanceByObjectTableIndex(int index, PairFilterType type);

    /// <summary>Sets or clears a filter by player name. Pass null for world if the name is unique.</summary>
    Task<bool> FilterPairAppearanceByPlayerName(string name, string? world, PairFilterType type);
}
