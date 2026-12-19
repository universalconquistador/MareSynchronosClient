using Dalamud.Plugin.Ipc.Exceptions;

namespace PlayerSync.Api;

/// <summary>Compatibility of the installed PlayerSync plugin with this API library.</summary>
public enum PlayerSyncApiAvailability
{
    /// <summary>The plugin supports the library's IPCs.</summary>
    Available,
    /// <summary>The version IPC is unavailable.</summary>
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
    public static readonly (uint Major, uint Minor) LibraryApiVersion = (1u, 1u);

    /// <summary>Checks the plugin's IPC version independently of its connection to the sync service.</summary>
    public static PlayerSyncApiAvailability CheckApiAvailability(this IPlayerSyncApi api)
    {
        (uint Major, uint Minor) version;
        try
        {
            version = api.Version();
        }
        catch (IpcNotReadyError)
        {
            return PlayerSyncApiAvailability.PlayerSyncMissing;
        }

        if (version.Major > LibraryApiVersion.Major)
        {
            return PlayerSyncApiAvailability.PlayerSyncTooNew;
        }

        return version.Major < LibraryApiVersion.Major || version.Minor < LibraryApiVersion.Minor ? PlayerSyncApiAvailability.PlayerSyncTooOld : PlayerSyncApiAvailability.Available;
    }
}