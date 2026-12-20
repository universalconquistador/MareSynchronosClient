using Dalamud.Plugin.Ipc.Exceptions;

namespace PlayerSync.Api;

/// <summary>Compatibility of the installed PlayerSync plugin with this API library.</summary>
public enum PlayerSyncApiAvailability
{
    /// <summary>The plugin supports the library's IPCs.</summary>
    Available,
    /// <summary>The revision IPC is unavailable.</summary>
    PlayerSyncMissing,
    /// <summary>The plugin predates this API revision.</summary>
    PlayerSyncTooOld,
    /// <summary>The plugin uses a newer major API revision.</summary>
    PlayerSyncTooNew,
}

/// <summary>Creates and checks the PlayerSync IPC client.</summary>
public static partial class PlayerSyncApi
{
    /// <summary>The IPC revision implemented by this library.</summary>
    public static readonly ApiRevision LibraryApiRevision = new(1, 0);

    /// <summary>Checks the plugin's IPC revision independently of its connection to the sync service.</summary>
    public static PlayerSyncApiAvailability CheckApiAvailability(this IPlayerSyncApi api)
    {
        ApiRevision revision;
        try
        {
            revision = api.GetPluginApiRevision();
        }
        catch (IpcNotReadyError)
        {
            return PlayerSyncApiAvailability.PlayerSyncMissing;
        }

        if (revision.Major > LibraryApiRevision.Major)
        {
            return PlayerSyncApiAvailability.PlayerSyncTooNew;
        }

        return revision.Major < LibraryApiRevision.Major || revision.Minor < LibraryApiRevision.Minor ? PlayerSyncApiAvailability.PlayerSyncTooOld : PlayerSyncApiAvailability.Available;
    }
}