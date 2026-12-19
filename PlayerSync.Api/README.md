# PlayerSync.Api

Reference the `PlayerSync.Api` NuGet package from your Dalamud plugin. Create one client using your plugin's own `IDalamudPluginInterface` and keep it for the lifetime of your subscriptions.

```csharp
using PlayerSync.Api;

using var playerSync = PlayerSyncApi.CreateIpcClient(pluginInterface);
if (playerSync.CheckApiAvailability() == PlayerSyncApiAvailability.Available && playerSync.IsServiceConnected())
{
    var uid = playerSync.GetCurrentCharacterUid();
}
```

`GetPluginApiRevision()` returns an `ApiRevision` with two integers, `Major` and `Minor`. The IPC revision is independent of the NuGet package version. `CheckApiAvailability()` requires the same major revision as `PlayerSyncApi.LibraryApiRevision` and a minor revision at least as high. `IsServiceConnected()` checks the connection to the sync service.

## GenericPlugin

Register state and message IDs under your own plugin. State callbacks receive a state ID and an object table index on the framework thread. Use the index in the same frame. Message callbacks receive a message ID and payload on a worker thread.

```csharp
if (playerSync.TryRegisterCustomState("Status", OnStatusChanged, StatePairVisibility.Everyone))
{
    var result = (GenericPluginApiResult)await playerSync.TrySetCustomState("Status", "Looking to chat");
}

void OnStatusChanged(string id, int index)
{
    var (found, value) = playerSync.TryGetCustomStateByObjectTableIndex(id, index);
    if (found)
    {
        // Use the latest value for this player in the current frame
    }
}
```

Use `MaxPayloadSizeBytes()` for the maximum UTF-8 payload size in bytes and `SendRateLimitMs()` for the minimum send interval in milliseconds. A message can target up to 100 recipients.

Before disposing the client, unregister the IDs you registered with `TryUnregisterCustomState` and `TryUnregisterCustomMessage`. Disposing the client removes its IPC event subscriptions.

## Legacy calls

Direct callers can continue to use `LoadMcdf`, `LoadMcdfAsync` and `GetHandledAddresses` under both the `MareSynchronos.` and `PlayerSync.` prefixes. The NuGet client uses the `PlayerSync.` calls.