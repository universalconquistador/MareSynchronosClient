using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.API.Dto;
using MareSynchronos.MareConfiguration;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using MareSynchronos.WebAPI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PlayerSync.Api;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MareSynchronos.Interop.Ipc;

public class IpcGenericPluginProvider : IHostedService, IMediatorSubscriber
{
    internal sealed class StateData(Action<string, int> callback, StatePairVisibility visibility, bool autoPush, bool reapplyCached)
    {
        public Action<string, int> Callback { get; } = callback;
        public StatePairVisibility StateVisibility { get; } = visibility;
        public bool AutoPush { get; } = autoPush;
        public bool ReapplyCached { get; } = reapplyCached;
        public SemaphoreSlim SendSemaphore { get; } = new(1, 1);
        public string LocalState { get; set; } = string.Empty;
        public Dictionary<string, string> PairStateData { get; } = new(StringComparer.Ordinal);
    }

    private readonly ILogger<IpcGenericPluginProvider> _logger;
    private readonly IDalamudPluginInterface _pi;
    private readonly PairManager _pairManager;
    private readonly ApiController _apiController;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly NotesConfigService _notesConfigService;

    private readonly object _lock = new();
    private readonly Dictionary<string, Task> _messageCallbackTasks = new(StringComparer.Ordinal);
    private readonly Dictionary<(string InternalName, string KeyId), StateData> _stateData = [];
    private readonly Dictionary<(string InternalName, string KeyId), Action<string, string>?> _messages = [];
    private readonly Dictionary<string, (string DisplayName, TaskCompletionSource<string?> Completion)> _pendingOnlineDirectPairAccess = new(StringComparer.Ordinal);

    private ICallGateProvider[] _functions = [];

    private bool _started;

    private static readonly JsonSerializerOptions GenericPluginJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public MareMediator Mediator { get; init; }

    public IpcGenericPluginProvider(ILogger<IpcGenericPluginProvider> logger, IDalamudPluginInterface pi, PairManager pairManager, ApiController apiController,
        MareMediator mareMediator, NotesConfigService notesConfigService, DalamudUtilService dalamudUtil)
    {
        _logger = logger;
        _pi = pi;
        _pairManager = pairManager;
        _apiController = apiController;
        _dalamudUtil = dalamudUtil;
        _notesConfigService = notesConfigService;
        Mediator = mareMediator;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // IPC constraints
        var maxPayloadSize = _pi.GetIpcProvider<int>($"PlayerSync.{nameof(IPlayerSyncApi.MaxPayloadSize)}");
        var sendRateLimitMs = _pi.GetIpcProvider<int>($"PlayerSync.{nameof(IPlayerSyncApi.SendRateLimitMs)}");

        // IPC State
        var registerState = _pi.GetIpcProvider<string, Action<string, int>, StatePairVisibility, bool, bool, bool>($"PlayerSync.{nameof(IPlayerSyncApi.TryRegisterCustomState)}");
        var setState = _pi.GetIpcProvider<string, string, Task<int>>($"PlayerSync.{nameof(IPlayerSyncApi.TrySetCustomState)}");
        var getStateByIndex = _pi.GetIpcProvider<string, int, (bool, string?)>($"PlayerSync.{nameof(IPlayerSyncApi.TryGetCustomStateByObjectTableIndex)}");
        var getStateByUid = _pi.GetIpcProvider<string, string, (bool, string?)>($"PlayerSync.{nameof(IPlayerSyncApi.TryGetCustomStateByUid)}");
        var getStateByPlayerName = _pi.GetIpcProvider<string, string, (bool, string?)>($"PlayerSync.{nameof(IPlayerSyncApi.TryGetCustomStateByPlayerName)}");
        var unregisterState = _pi.GetIpcProvider<string, bool>($"PlayerSync.{nameof(IPlayerSyncApi.TryUnregisterCustomState)}");

        // IPC Messages
        var registerMessage = _pi.GetIpcProvider<string, Action<string, string>?, bool>($"PlayerSync.{nameof(IPlayerSyncApi.TryRegisterCustomMessage)}");
        var sendMessage = _pi.GetIpcProvider<string, string, int[], Task<int>>($"PlayerSync.{nameof(IPlayerSyncApi.TrySendCustomMessageToTargetObjectTableIndexes)}");
        var sendMessageToTargetUids = _pi.GetIpcProvider<string, string, string[], Task<int>>($"PlayerSync.{nameof(IPlayerSyncApi.TrySendCustomMessageToTargetUids)}");
        var sendMessageToTargetPlayerNames = _pi.GetIpcProvider<string, string, string[], Task<int>>($"PlayerSync.{nameof(IPlayerSyncApi.TrySendCustomMessageToTargetPlayerNames)}");
        var unregisterMessage = _pi.GetIpcProvider<string, bool>($"PlayerSync.{nameof(IPlayerSyncApi.TryUnregisterCustomMessage)}");

        // Direct Pair access
        var requestOnlineDirectPairAccess = _pi.GetIpcProvider<Task<string?>>($"PlayerSync.{nameof(IPlayerSyncApi.RequestOnlineDirectPairAccess)}");
        var getOnlineDirectPairs = _pi.GetIpcProvider<string, (string UID, string Ident)[]?>($"PlayerSync.{nameof(IPlayerSyncApi.GetOnlineDirectPairs)}");

        // Registrations
        maxPayloadSize.RegisterFunc(() => GenericPluginData.IpcMaxPayloadBytes);
        sendRateLimitMs.RegisterFunc(() => GenericPluginData.IpcSendRateLimitMs);
        registerState.RegisterFunc((id, callback, visibility, autoPush, reapplyCached) => RegisterState(id, callback, visibility, autoPush, reapplyCached, GetPluginName(registerState)));
        setState.RegisterFunc(async (id, payload) => (int)await SetState(id, payload, GetPluginName(setState)).ConfigureAwait(false));
        getStateByIndex.RegisterFunc((id, index) => GetStateByObjectTableIndex(id, index, GetPluginName(getStateByIndex)));
        getStateByUid.RegisterFunc((id, uid) => GetStateByUid(id, uid, GetPluginName(getStateByUid)));
        getStateByPlayerName.RegisterFunc((id, playerName) => GetStateByPlayerName(id, playerName, GetPluginName(getStateByPlayerName)));
        unregisterState.RegisterFunc(id => UnregisterState(id, GetPluginName(unregisterState)));
        registerMessage.RegisterFunc((id, callback) => RegisterMessage(id, callback, GetPluginName(registerMessage)));
        sendMessage.RegisterFunc(async (id, payload, objectIds) => (int)await SendMessageToObjectTableIndexes(id, payload, objectIds, GetPluginName(sendMessage)).ConfigureAwait(false));
        sendMessageToTargetUids.RegisterFunc(async (id, payload, uids) => (int)await SendMessage(id, payload, uids, GetPluginName(sendMessageToTargetUids), pairsArePlayerNames: false).ConfigureAwait(false));
        sendMessageToTargetPlayerNames.RegisterFunc(async (id, payload, names) => (int)await SendMessage(id, payload, names, GetPluginName(sendMessageToTargetPlayerNames), pairsArePlayerNames: true).ConfigureAwait(false));
        unregisterMessage.RegisterFunc(id => UnregisterMessage(id, GetPluginName(unregisterMessage)));
        requestOnlineDirectPairAccess.RegisterFunc(() => RequestOnlineDirectPairAccess(requestOnlineDirectPairAccess.GetContext()?.SourcePlugin));
        getOnlineDirectPairs.RegisterFunc(key => GetOnlineDirectPairs(key, GetPluginName(getOnlineDirectPairs)));

        _functions = [
            maxPayloadSize,
            sendRateLimitMs,
            registerState,
            setState,
            getStateByIndex,
            getStateByUid,
            getStateByPlayerName,
            unregisterState,
            registerMessage,
            sendMessage,
            unregisterMessage,
            sendMessageToTargetUids,
            sendMessageToTargetPlayerNames,
            requestOnlineDirectPairAccess,
            getOnlineDirectPairs
        ];

        _pi.ActivePluginsChanged += OnActivePluginsChanged;
        lock (_lock)
        {
            _started = true;
        }

        // questionable if this should go here or not, easiest if it does
        // there is wiring for other json payload processing in separate handler classes
        Mediator.Subscribe<JsonDataTypeMessage>(this, (msg) => _ = ReceiveAndProcessDto(msg.Dto));
        _pairManager.PairIsNowVisible += OnPairIsNowVisible; // prevents a circular dependency

        return Task.CompletedTask;
    }

    internal static int MaxPayloadBytes => GenericPluginData.IpcMaxPayloadBytes;

    internal static int MaxRecipients => GenericPluginData.IpcMaxRecipients;

    internal static int SendRateLimitMs => GenericPluginData.IpcSendRateLimitMs;

    internal static int MaxIdLength => GenericPluginData.IpcMaxIdLength;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _pi.ActivePluginsChanged -= OnActivePluginsChanged;
        _pairManager.PairIsNowVisible -= OnPairIsNowVisible;
        Mediator.UnsubscribeAll(this);

        lock (_lock)
        {
            _started = false;
            _stateData.Clear();
            _messages.Clear();
            _messageCallbackTasks.Clear();

            foreach (var pending in _pendingOnlineDirectPairAccess.Values)
            {
                pending.Completion.TrySetResult(null);
            }
            _pendingOnlineDirectPairAccess.Clear();
        }

        foreach (var function in _functions)
        {
            function.UnregisterFunc();
        }

        _functions = [];

        return Task.CompletedTask;
    }

    // clean up any registerd callbacks if the plugin forgot/did not/could not
    private void OnActivePluginsChanged(IActivePluginsChangedEventArgs args)
    {
        if (args.Kind != PluginListInvalidationKind.Unloaded)
        {
            return;
        }

        lock (_lock)
        {
            foreach (var plugin in args.AffectedInternalNames)
            {
                foreach (var key in _stateData.Keys.Where(key => key.InternalName == plugin).ToArray())
                {
                    _stateData.Remove(key);
                }

                foreach (var key in _messages.Keys.Where(key => key.InternalName == plugin).ToArray())
                {
                    _messages.Remove(key);
                }

                _messageCallbackTasks.Remove(plugin);
                if (_pendingOnlineDirectPairAccess.Remove(plugin, out var pending))
                {
                    pending.Completion.TrySetResult(null);
                }
            }
        }
    }

    internal List<(string InternalName, string Id, string Payload)> GetLocalStateData()
    {
        lock (_lock)
        {
            return _stateData.Where(data => !string.IsNullOrEmpty(data.Value.LocalState) && data.Value.AutoPush).Select(data => (data.Key.InternalName, data.Key.KeyId, data.Value.LocalState)).ToList();
        }
    }

    internal async Task InvokeStateCallbacksByUid(string uid)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        if (string.IsNullOrWhiteSpace(uid) || !_pairManager.TryGetPairByUserData(new(uid), out var pair) || pair == null || !IsValidPair(pair))
        {
            return;
        }

        KeyValuePair<(string InternalName, string KeyId), StateData>[] registeredGenericPlugins;
        lock (_lock)
        {
            registeredGenericPlugins = _stateData.Where(state => state.Value.ReapplyCached && state.Value.PairStateData.ContainsKey(uid) && pair.PairStateVisibility(state.Value.StateVisibility)).ToArray();
        }

        if (registeredGenericPlugins.Length > 0)
        {
            await InvokeStateCallbacksOnFramework(pair, pair.HashedCID, registeredGenericPlugins, true).ConfigureAwait(false);
        }
    }

    internal async Task<GenericPluginApiResult> SendStateAsync(string plugin, string id, string? newValue, string[]? targetUids = null, CancellationToken cancellationToken = default)
    {
        var key = (plugin, id);

        StateData? stateData;
        lock (_lock)
        {
            if (!_stateData.TryGetValue(key, out stateData))
            {
                return GenericPluginApiResult.BadRequest;
            }
        }

        if (newValue != null)
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding); // punt off framework thread

            if (!GenericPluginData.IsValid(newValue))
            {
                return GenericPluginApiResult.BadRequest;
            }
        }

        await stateData.SendSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            string payload;
            lock (_lock)
            {
                if (!_apiController.IsConnected || !_stateData.TryGetValue(key, out var state) || state != stateData)
                {
                    return GenericPluginApiResult.BadRequest;
                }

                if (newValue != null)
                {
                    state.LocalState = newValue; // maybe this should go before the IsConnected test
                }
                else if (!state.AutoPush || string.IsNullOrEmpty(state.LocalState))
                {
                    return GenericPluginApiResult.BadRequest;
                }

                payload = state.LocalState;
            }

            return await _apiController.SendGenericPluginStateToVisiblePairsAsync(plugin, id, payload, stateData.StateVisibility, newValue == null ? targetUids ?? [] : null).ConfigureAwait(false);
        }
        finally
        {
            stateData.SendSemaphore.Release();
        }
    }

    internal (string InternalName, string DisplayName, Task Completion)? GetPendingOnlineDirectPairAccess()
    {
        lock (_lock)
        {
            if (_pendingOnlineDirectPairAccess.Count == 0)
            {
                return null;
            }

            var pending = _pendingOnlineDirectPairAccess.First();

            return (pending.Key, pending.Value.DisplayName, pending.Value.Completion.Task);
        }
    }

    internal void ResolveOnlineDirectPairAccess((string InternalName, string DisplayName, Task Completion) request, bool allow)
    {
        var internalName = request.InternalName;
        lock (_lock)
        {
            // a reloaded plugin can have a new request under the same internal name
            if (!_pendingOnlineDirectPairAccess.TryGetValue(internalName, out var pending) || pending.Completion.Task != request.Completion)
            {
                return;
            }

            string? key = null;
            if (allow) // if the user allows access, generate a key and save it for this plugin id
            {
                key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                _notesConfigService.Current.OnlineDirectPairAccess[internalName] = new(pending.DisplayName, key);
                _notesConfigService.Save();
            }

            _pendingOnlineDirectPairAccess.Remove(internalName);
            pending.Completion.TrySetResult(key); // mark this task done so we can return the key to the calling plugin
        }
    }

    // this is used in the UI
    internal (string InternalName, string DisplayName, bool HasDirectPairAccess)[] GetPluginAccess()
    {
        Dictionary<string, string> approvedPlugins;
        string[] internalNames;
        lock (_lock)
        {
            approvedPlugins = _notesConfigService.Current.OnlineDirectPairAccess.ToDictionary(plugin => plugin.Key, plugin => plugin.Value.DisplayName, StringComparer.Ordinal);
            internalNames = _stateData.Keys.Concat(_messages.Keys).Select(key => key.InternalName).Union(approvedPlugins.Keys, StringComparer.Ordinal).ToArray();
        }

        if (internalNames.Length == 0)
        {
            return [];
        }

        var installedPlugins = _pi.InstalledPlugins;
        var plugins = internalNames.Select(internalName =>
        {
            var hasAccess = approvedPlugins.TryGetValue(internalName, out var savedName);
            var installedPlugin = installedPlugins.FirstOrDefault(plugin =>string.Equals(plugin.InternalName, internalName, StringComparison.Ordinal));
            var displayName = installedPlugin?.Name ?? savedName ?? internalName;

            return (InternalName: internalName, DisplayName: displayName, HasDirectPairAccess: hasAccess);
        });

        var sortedPlugins = plugins.OrderBy(plugin => plugin.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(plugin => plugin.InternalName, StringComparer.Ordinal);

        return sortedPlugins.ToArray();
    }

    internal void RevokeOnlineDirectPairAccess(string internalName)
    {
        lock (_lock)
        {
            if (_notesConfigService.Current.OnlineDirectPairAccess.TryRemove(internalName, out _))
            {
                _notesConfigService.Save();
            }
        }
    }

    private void OnPairIsNowVisible(string uid)
    {
        _ = InvokeStateCallbacksByUid(uid);
    }

    private async Task InvokeStateCallbacksOnFramework(Pair pair, string senderIdent, KeyValuePair<(string InternalName, string KeyId), StateData>[] registeredGenericPlugins, bool reapplyCached)
    {
        if (string.IsNullOrEmpty(senderIdent))
        {
            return;
        }

        var pairUid = pair.UserData.UID;
        foreach (var (plugin, pluginData) in registeredGenericPlugins)
        {
            // this will let each callback run on its own framework tick vs stuffing many in one framework call
            // if a player has many plugins/registered callbacks, calling them all in one framework update could hitch badly
            // if the pair becomes invalid between frames we return out since this gets batched and scheduled 1 tick apart
            var canInvokeNextCallback = await _dalamudUtil.RunOnNextFrameworkTick(() =>
            {
                if (!_apiController.IsConnected || _dalamudUtil.IsZoning || !_pairManager.TryGetPairByUserData(new(pairUid), out var currentPair)
                    || currentPair != pair || !IsValidPair(pair) || (reapplyCached && !pair.IsVisible))
                {
                    return false;
                }

                if (!_dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(pair.ContendId, out var address, out var index)
                    || !string.Equals(_dalamudUtil.GetHashedCIDFromPlayerPointer(address), senderIdent, StringComparison.Ordinal))
                {
                    return false;
                }

                lock (_lock)
                {
                    if (!_stateData.TryGetValue(plugin, out var stateData) || stateData != pluginData || (reapplyCached && !stateData.ReapplyCached)
                        || !stateData.PairStateData.ContainsKey(pairUid) || !pair.PairStateVisibility(stateData.StateVisibility))
                    {
                        return true;
                    }
                }

                try
                {
                    pluginData.Callback(plugin.KeyId, index);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Generic plugin {plugin} state callback {id} failed for {uid}", plugin.InternalName, plugin.KeyId, pairUid);
                }

                return true;
            }).ConfigureAwait(false);

            if (!canInvokeNextCallback)
            {
                return;
            }
        }
    }

    private Task<string?> RequestOnlineDirectPairAccess(IExposedPlugin? plugin) // https://dalamud.dev/api/Dalamud.Plugin/Interfaces/IExposedPlugin
    {
        if (plugin == null || string.IsNullOrWhiteSpace(plugin.InternalName))
        {
            return Task.FromResult<string?>(null);
        }

        var internalName = plugin.InternalName; // this should be unique among all active plugins
        lock (_lock)
        {
            if (!_started)
            {
                return Task.FromResult<string?>(null);
            }

            // if this plugin already has a valid key, just return it
            if (_notesConfigService.Current.OnlineDirectPairAccess.TryGetValue(internalName, out var approvedPlugin))
            {
                return Task.FromResult<string?>(approvedPlugin.Key);
            }

            if (!_pendingOnlineDirectPairAccess.TryGetValue(internalName, out var pending))
            {
                // this uses a TaskCompletionSource
                // we use this since the user needs to make a UI decission without blocking
                pending = (plugin.Name, new(TaskCreationOptions.RunContinuationsAsynchronously));
                _pendingOnlineDirectPairAccess.Add(internalName, pending);
            }

            return pending.Completion.Task;
        }
    }

    private (string UID, string Ident)[]? GetOnlineDirectPairs(string key, string? plugin)
    {
        if (string.IsNullOrWhiteSpace(plugin) || string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        lock (_lock)
        {
            if (!_started || !_notesConfigService.Current.OnlineDirectPairAccess.TryGetValue(plugin, out var approvedPlugin) || !string.Equals(approvedPlugin.Key, key, StringComparison.Ordinal))
            {
                return null;
            }
        }

        if (!_apiController.IsConnected) // we could get API calls while we're not connected to the service
        {
            return [];
        }

        return _pairManager.DirectPairs
            .Where(pair => pair.IsOnline && pair.IndividualPairStatus == IndividualPairStatus.Bidirectional)
            .Select(pair => (UID: pair.UserData.UID, Ident: pair.HashedCID)) // this is what we're returning via IPC for now
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Ident))
            .ToArray();
    }

    private bool RegisterState(string id, Action<string, int> callback, StatePairVisibility visibility, bool autoPush, bool reapplyCached, string? plugin)
    {
        if (callback == null || plugin == null || !IsValidId(plugin) || !IsValidId(id))
        {
            return false;
        }

        lock (_lock)
        {
            if (!_started)
            {
                return false;
            }

            _logger.LogTrace("Registering State with id {id} from plugin {plugin}", id, plugin);

            var registered = _stateData.TryAdd((plugin, id), new StateData(callback, visibility, autoPush, reapplyCached));
            if (!registered)
            {
                _logger.LogWarning("Plugin {plugin} failed to register a state with id: {id}", plugin, id);

                return false;
            }

            return true;
        }
    }

    private Task<GenericPluginApiResult> SetState(string id, string payload, string? plugin)
    {
        if (!_apiController.IsConnected || plugin == null || id == null || payload == null)
        {
            return Task.FromResult(GenericPluginApiResult.BadRequest);
        }

        return SendStateAsync(plugin, id, newValue: payload);
    }

    private (bool, string?) GetStateByUid(string id, string uid, string? plugin)
    {
        if (id == null || plugin == null || string.IsNullOrWhiteSpace(uid) || !_pairManager.TryGetPairByUserData(new(uid), out var pair) || pair == null || !IsValidPair(pair))
        {
            return default;
        }

        lock (_lock)
        {
            if (_stateData.TryGetValue((plugin, id), out var state) && pair.PairStateVisibility(state.StateVisibility) && state.PairStateData.TryGetValue(uid, out var payload))
            {
                return (true, payload);
            }
        }

        return default;
    }

    private (bool, string?) GetStateByObjectTableIndex(string id, int index, string? plugin)
    {
        if (!_dalamudUtil.IsOnFrameworkThread || id == null || plugin == null)
        {
            return default;
        }

        var targetPlayer = GetGenericPluginPairDataByIndex([index]);

        // we'll never get > 1, but make sure it's not 0, too
        return targetPlayer.Count == 1 ? GetStateByUid(id, targetPlayer[0].Uid, plugin) : default;
    }

    private (bool, string?) GetStateByPlayerName(string id, string playerName, string? plugin)
    {
        if (id == null || plugin == null || string.IsNullOrWhiteSpace(playerName))
        {
            return default;
        }

        var pair = _pairManager.EnumerateOnlinePairs().FirstOrDefault(pair => string.Equals(pair.PlayerNameWorld, playerName, StringComparison.OrdinalIgnoreCase));

        return pair != null ? GetStateByUid(id, pair.UserData.UID, plugin) : default;
    }

    private bool UnregisterState(string id, string? plugin)
    {
        lock (_lock)
        {
            _logger.LogTrace("Unregistering State with id {id} from plugin {plugin}", id, plugin);

            return id != null && plugin != null && _stateData.Remove((plugin, id));
        }
    }

    private bool RegisterMessage(string id, Action<string, string>? callback, string? plugin)
    {
        if (plugin == null || !IsValidId(plugin) || !IsValidId(id))
        {
            return false;
        }

        lock (_lock)
        {
            if (!_started)
            {
                return false;
            }

            _logger.LogTrace("Registering Message with id {id} from plugin {plugin}", id, plugin);

            var registered = _messages.TryAdd((plugin, id), callback);
            if (!registered)
            {
                _logger.LogWarning("Plugin {plugin} failed to register a message with id: {id}", plugin, id);

                return false;
            }

            return true;
        }
    }

    private Task<GenericPluginApiResult> SendMessageToObjectTableIndexes(string id, string payload, int[] objectIndexes, string? plugin)
    {
        if (!_dalamudUtil.IsOnFrameworkThread || objectIndexes == null || objectIndexes.Length == 0 || objectIndexes.Length > MaxRecipients || plugin == null || !IsRegistered(id, plugin))
        {
            return Task.FromResult(GenericPluginApiResult.BadRequest);
        }

        var targetUids = GetGenericPluginPairDataByIndex(objectIndexes).Select(pair => pair.Uid).Distinct(StringComparer.Ordinal).ToArray();

        return SendMessage(id, payload, targetUids, plugin, pairsArePlayerNames: false);
    }

    private Task<GenericPluginApiResult> SendMessage(string id, string payload, string[] pairs, string? plugin, bool pairsArePlayerNames)
    {
        if (pairs == null || pairs.Length == 0 || plugin == null || !IsRegistered(id, plugin))
        {
            return Task.FromResult(GenericPluginApiResult.BadRequest);
        }

        _logger.LogTrace("Plugin {plugin} sending messing with id {id} to {count} pairs", plugin, id, pairs.Length);

        return _apiController.SendGenericPluginDataAsync(plugin, id, payload, pairs, pairsArePlayerNames);
    }

    private bool UnregisterMessage(string id, string? plugin)
    {
        lock (_lock)
        {
            _logger.LogTrace("Unregistering Message with id {id} from plugin {plugin}", id, plugin);

            return id != null && plugin != null && _messages.Remove((plugin, id));
        }
    }

    private async Task ReceiveAndProcessDto(JsonDataTypeDto dto)
    {
        if (dto.JsonDataType != JsonDataType.GenericPlugin || !_apiController.IsConnected || string.IsNullOrWhiteSpace(dto.JsonData))
        {
            return;
        }

        string pluginId = "";
        try
        {
            GenericPluginData? data;
            try
            {
                data = JsonSerializer.Deserialize<GenericPluginData>(dto.JsonData, GenericPluginJsonOptions);
            }
            catch (JsonException)
            {
                return;
            }

            if (data == null || !IsValidId(data.PluginId) || !IsValidId(data.Id) || !GenericPluginData.IsValid(data.Payload))
            {
                return;
            }

            pluginId = data.PluginId;

            if (!_apiController.IsConnected || !_pairManager.TryGetPairByUserData(dto.UserData, out var pair) || pair == null || !IsValidPair(pair))
            {
                return;
            }

            // handle state data
            var key = (data.PluginId, data.Id);
            if (data.IsState)
            {
                var senderIdent = pair.HashedCID;
                StateData? stateData;
                lock (_lock)
                {
                    if (!_stateData.TryGetValue(key, out stateData) || !pair.PairStateVisibility(stateData.StateVisibility))
                    {
                        return;
                    }

                    stateData.PairStateData[dto.UserData.UID] = data.Payload;
                }

                await InvokeStateCallbacksOnFramework(pair, senderIdent, [new(key, stateData)], reapplyCached: false).ConfigureAwait(false);

                return;
            }

            // handle message data
            // We need to move the work off the Mediator so that a slow callback doesn't stall our processing/Mediator queue
            Task pendingTask;
            lock (_lock)
            {
                if (!_messages.TryGetValue(key, out var callback) || callback == null)
                {
                    return;
                }

                var previousTask = _messageCallbackTasks.GetValueOrDefault(data.PluginId, Task.CompletedTask);
                pendingTask = Task.Run(async () =>
                {
                    await previousTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); // so we can keep going if one callback fails

                    // check again in case there are many callbacks to process
                    if (!_apiController.IsConnected || !_pairManager.TryGetPairByUserData(dto.UserData, out var currentPair) || currentPair != pair || !IsValidPair(pair))
                    {
                        return;
                    }

                    lock (_lock)
                    {
                        if (_messages.GetValueOrDefault(key) != callback)
                        {
                            return;
                        }
                    }

                    callback(data.Id, data.Payload);
                });

                _messageCallbackTasks[data.PluginId] = pendingTask;
            }

            await pendingTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to handle generic plugin {plugin} data from {uid}", pluginId, dto.UserData?.UID);
        }
    }

    private List<(string Uid, string Ident)> GetGenericPluginPairDataByIndex(int[] objectTableIndexes)
    {
        if (!_dalamudUtil.IsOnFrameworkThread || _dalamudUtil.IsZoning)
        {
            return [];
        }

        List<(string Uid, string Ident)> pairData = [];
        foreach (var idx in objectTableIndexes.Distinct())
        {
            var character = _dalamudUtil.GetCharacterFromObjectTableByIndex(idx);
            if (character == null || character.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc || character.Address == nint.Zero || !character.IsValid())
            {
                continue;
            }

            var ident = _dalamudUtil.GetHashedCIDFromPlayerPointer(character.Address);
            if (!string.IsNullOrEmpty(ident) && _pairManager.TryGetPairByIdent(ident, out var pair) && pair != null && IsValidPair(pair))
            {
                pairData.Add((pair.UserData.UID, ident));
            }
        }

        return pairData;
    }

    private static string? GetPluginName(ICallGateProvider provider)
    {
        return provider.GetContext()?.SourcePlugin?.InternalName;
    }

    private bool IsRegistered(string id, string plugin, GenericPluginDataType dataType = GenericPluginDataType.Message)
    {
        if (id == null)
        {
            return false;
        }

        lock (_lock)
        {
            return dataType == GenericPluginDataType.State ? _stateData.ContainsKey((plugin, id)) : _messages.ContainsKey((plugin, id));
        }
    }

    private static bool IsValidId(string? id)
    {
        return !string.IsNullOrWhiteSpace(id) && id.Length <= MaxIdLength;
    }

    private static bool IsValidPair(Pair pair)
    {
        return pair.IsPaired && pair.IsOnline && !pair.IsPaused && !pair.UserPair.OtherPermissions.IsPaused();
    }
}