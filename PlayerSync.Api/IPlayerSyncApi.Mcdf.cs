using Dalamud.Game.ClientState.Objects.Types;

namespace PlayerSync.Api;

public partial interface IPlayerSyncApi
{
    /// <summary>Starts loading an MCDF for the target. Call on the framework thread.</summary>
    /// <returns>Whether the target was resolved and the load was queued.</returns>
    bool LoadMcdf(string path, IGameObject chara);

    /// <summary>Loads an MCDF for the target. Call on the framework thread and await the result.</summary>
    Task<bool> LoadMcdfAsync(string path, IGameObject chara);

    /// <summary>Gets the player addresses currently handled by PlayerSync. Use them on the framework thread in the current frame.</summary>
    List<nint> GetHandledAddresses();
}