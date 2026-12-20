using HQIPC;

namespace PlayerSync.Api;

/// <summary>PlayerSync IPCs. Create a client with <see cref="PlayerSyncApi.CreateIpcClient"/>.</summary>
[IpcInterface("PlayerSync")]
public partial interface IPlayerSyncApi
{
    /// <summary>Gets the IPC revision provided by the installed PlayerSync plugin.</summary>
    ApiRevision GetPluginApiRevision();

    /// <summary>Gets the current character UID or an empty string if unavailable.</summary>
    string GetCurrentCharacterUid();

    /// <summary>Whether PlayerSync is connected to the sync service.</summary>
    bool IsServiceConnected();

    /// <summary>Whether character select name notifications are enabled.</summary>
    bool GetSendCharacterSelectNameNotifications();

    /// <summary>Changes the character select name notification setting.</summary>
    Task<bool> SetSendCharacterSelectNameNotifications(bool enabled);

    /// <summary>Raised when the character select name notification setting changes.</summary>
    event Action<bool> SendCharacterSelectNameNotificationsChanged;

    /// <summary>Whether ZoneSync is enabled.</summary>
    bool GetZoneSyncEnabled();

    /// <summary>Sets ZoneSync enablement. Enabling requires prior user confirmation in PlayerSync.</summary>
    Task<bool> SetZoneSyncEnabled(bool enabled);

    /// <summary>Raised when the ZoneSync enabled setting changes.</summary>
    event Action<bool> ZoneSyncEnabledChanged;
}