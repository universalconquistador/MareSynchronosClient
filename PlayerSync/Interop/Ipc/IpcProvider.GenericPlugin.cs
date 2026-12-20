using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using PlayerSync.Api;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace MareSynchronos.Interop.Ipc;

public partial class IpcProvider
{
    private readonly ConcurrentDictionary<string, ICallGateProvider> _callerGates = new(StringComparer.Ordinal);

    // HQIPC registers the function and GetIpcProvider gives us a handle to the same channel for GetContext()
    // Dalamud keeps the caller on the thread it was invoked on
    // Check the SourcePlugin before awaiting or making another IPC call, else it can be null
    // https://dalamud.dev/api/Dalamud.Plugin/Interfaces/IDalamudPluginInterface/
    // https://dalamud.dev/api/Dalamud.Plugin.Ipc/Interfaces/ICallGateProvider/
    // https://dalamud.dev/api/Dalamud.Plugin.Ipc/Classes/IpcContext/
    // We use this setup to avoid calling anyone who registers to a channel, instead, we invoke only the calling plugins callback
    // There are some caveats to this method and some potential lifecycle issues, etc.
    private IExposedPlugin? GetCallingPlugin([CallerMemberName] string memberName = "")
    {
        var gate = _callerGates.GetOrAdd(memberName, static (name, pi) => pi.GetIpcProvider<object>($"PlayerSync.{name}"), _pi);

        return gate.GetContext()?.SourcePlugin;
    }

    // IPC constraints
    public int MaxPayloadSizeBytes() => IpcGenericPluginProvider.MaxPayloadBytes;

    public int SendRateLimitMs() => IpcGenericPluginProvider.SendRateLimitMs;

    // IPC State
    public bool TryRegisterCustomState(string stateId, Action<string, int> callback, StatePairVisibility statePairVisibility,
        bool autoPushStateDataToVisiblePairs = true, bool invokeCallbackWhenExistingVisiblePairsBecomesVisibleAgain = true)
        => _genericPluginProvider.RegisterState(stateId, callback, statePairVisibility, autoPushStateDataToVisiblePairs,
            invokeCallbackWhenExistingVisiblePairsBecomesVisibleAgain, GetCallingPlugin()?.InternalName);

    public async Task<int> TrySetCustomState(string stateId, string newValue) => (int)await _genericPluginProvider.SetState(stateId, newValue, GetCallingPlugin()?.InternalName).ConfigureAwait(false);

    public (bool Success, string? Value) TryGetCustomStateByObjectTableIndex(string stateId, int characterObjectId) => _genericPluginProvider.GetStateByObjectTableIndex(stateId, characterObjectId, GetCallingPlugin()?.InternalName);

    public (bool Success, string? Value) TryGetCustomStateByUid(string stateId, string uid) => _genericPluginProvider.GetStateByUid(stateId, uid, GetCallingPlugin()?.InternalName);

    public (bool Success, string? Value) TryGetCustomStateByPlayerName(string stateId, string playerName) => _genericPluginProvider.GetStateByPlayerName(stateId, playerName, GetCallingPlugin()?.InternalName);

    public bool TryUnregisterCustomState(string stateId) => _genericPluginProvider.UnregisterState(stateId, GetCallingPlugin()?.InternalName);

    // IPC Messages
    public bool TryRegisterCustomMessage(string messageId, Action<string, string>? callback = null) => _genericPluginProvider.RegisterMessage(messageId, callback, GetCallingPlugin()?.InternalName);

    public async Task<int> TrySendCustomMessageToTargetObjectTableIndexes(string messageId, string payload, int[] recipientCharacterObjectIndexes)
        => (int)await _genericPluginProvider.SendMessageToObjectTableIndexes(messageId, payload, recipientCharacterObjectIndexes, GetCallingPlugin()?.InternalName).ConfigureAwait(false);

    public async Task<int> TrySendCustomMessageToTargetUids(string messageId, string payload, string[] recipientUids)
        => (int)await _genericPluginProvider.SendMessage(messageId, payload, recipientUids, GetCallingPlugin()?.InternalName, pairsArePlayerNames: false).ConfigureAwait(false);

    public async Task<int> TrySendCustomMessageToTargetPlayerNames(string messageId, string payload, string[] recipientPlayerNames)
        => (int)await _genericPluginProvider.SendMessage(messageId, payload, recipientPlayerNames, GetCallingPlugin()?.InternalName, pairsArePlayerNames: true).ConfigureAwait(false);

    public bool TryUnregisterCustomMessage(string messageId) => _genericPluginProvider.UnregisterMessage(messageId, GetCallingPlugin()?.InternalName);

    // Direct Pair access
    public Task<string?> RequestOnlineDirectPairAccess() => _genericPluginProvider.RequestOnlineDirectPairAccess(GetCallingPlugin());

    public (string UID, ulong ContentId)[]? GetOnlineDirectPairs(string key) => _genericPluginProvider.GetOnlineDirectPairs(key, GetCallingPlugin()?.InternalName);
}
