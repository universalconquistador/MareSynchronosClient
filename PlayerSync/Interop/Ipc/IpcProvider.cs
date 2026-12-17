using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using MareSynchronos.MareConfiguration;
using MareSynchronos.Services.Configuration;
using MareSynchronos.PlayerData.Handlers;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using MareSynchronos.WebAPI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PlayerSync.PlayerData.Pairs;
using System.Collections.Concurrent;

namespace MareSynchronos.Interop.Ipc;

public partial class IpcProvider : IHostedService, IMediatorSubscriber
{
    private readonly ILogger<IpcProvider> _logger;
    private readonly IDalamudPluginInterface _pi;
    private readonly CharaDataManager _charaDataManager;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly ApiController _apiController;
    private readonly MareConfigService _configService;
    private readonly GroupZoneSyncManager _zoneSyncManager;
    private readonly PairManager _pairManager;
    private readonly PerformanceConfigurationManager _performanceConfigurationManager;
    private readonly ConcurrentDictionary<GameObjectHandler, byte> _activeGameObjectHandlers = [];
    private readonly List<Action> _unregisterIpcs = [];

    public MareMediator Mediator { get; init; }

    public IpcProvider(ILogger<IpcProvider> logger, IDalamudPluginInterface pi,
        CharaDataManager charaDataManager, MareMediator mareMediator, DalamudUtilService dalamudUtil,
        ApiController apiController, PairManager pairManager, PerformanceConfigurationManager performanceConfigurationManager,
        MareConfigService configService, GroupZoneSyncManager zoneSyncManager)
    {
        _logger = logger;
        _pi = pi;
        _charaDataManager = charaDataManager;
        _dalamudUtil = dalamudUtil;
        _apiController = apiController;
        _configService = configService;
        _zoneSyncManager = zoneSyncManager;
        _pairManager = pairManager;
        _performanceConfigurationManager = performanceConfigurationManager;
        Mediator = mareMediator;

        Mediator.Subscribe<GameObjectHandlerCreatedMessage>(this, (msg) =>
        {
            if (msg.OwnedObject) return;
            _activeGameObjectHandlers.TryAdd(msg.GameObjectHandler, 0);
        });
        Mediator.Subscribe<GameObjectHandlerDestroyedMessage>(this, (msg) =>
        {
            if (msg.OwnedObject) return;
            _activeGameObjectHandlers.TryRemove(msg.GameObjectHandler, out _);
        });
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting IpcProviderService");

        RegisterMcdfIpcs("MareSynchronos");
        var mareHandledAddresses = _pi.GetIpcProvider<List<nint>>("MareSynchronos.GetHandledAddresses");
        mareHandledAddresses.RegisterFunc(GetHandledAddresses);
        _unregisterIpcs.Add(mareHandledAddresses.UnregisterFunc);

        RegisterMcdfIpcs("PlayerSync");
        var playerSyncHandledAddresses = _pi.GetIpcProvider<List<nint>>("PlayerSync.GetHandledAddresses");
        playerSyncHandledAddresses.RegisterFunc(GetHandledAddresses);
        _unregisterIpcs.Add(playerSyncHandledAddresses.UnregisterFunc);

        var currentServiceUid = _pi.GetIpcProvider<string>("PlayerSync.GetCurrentServiceUid");
        currentServiceUid.RegisterFunc(GetCurrentServiceUid);
        _unregisterIpcs.Add(currentServiceUid.UnregisterFunc);

        var isServiceConnected = _pi.GetIpcProvider<bool>("PlayerSync.IsServiceConnected");
        isServiceConnected.RegisterFunc(() => _apiController.IsConnected);
        _unregisterIpcs.Add(isServiceConnected.UnregisterFunc);

        var getSendNames = _pi.GetIpcProvider<bool>("PlayerSync.GetSendCharacterSelectNameNotifications");
        getSendNames.RegisterFunc(() => _configService.Current.SendCharacterSelectNameNotifications);
        _unregisterIpcs.Add(getSendNames.UnregisterFunc);

        var setSendNames = _pi.GetIpcProvider<bool, Task<bool>>("PlayerSync.SetSendCharacterSelectNameNotifications");
        setSendNames.RegisterFunc(SetSendCharacterSelectNameNotifications);
        _unregisterIpcs.Add(setSendNames.UnregisterFunc);

        var sendNamesChanged = _pi.GetIpcProvider<bool, object>("PlayerSync.SendCharacterSelectNameNotificationsChanged");
        Mediator.Subscribe<SendCharacterSelectNameNotificationsChangedMessage>(this, msg => sendNamesChanged.SendMessage(msg.Enabled));

        var getZoneSyncEnabled = _pi.GetIpcProvider<bool>("PlayerSync.GetZoneSyncEnabled");
        getZoneSyncEnabled.RegisterFunc(() => _zoneSyncManager.ZoneSyncEnabled);
        _unregisterIpcs.Add(getZoneSyncEnabled.UnregisterFunc);

        var setZoneSyncEnabled = _pi.GetIpcProvider<bool, Task<bool>>("PlayerSync.SetZoneSyncEnabled");
        setZoneSyncEnabled.RegisterFunc(SetZoneSyncEnabled);
        _unregisterIpcs.Add(setZoneSyncEnabled.UnregisterFunc);

        var zoneSyncEnabledChanged = _pi.GetIpcProvider<bool, object>("PlayerSync.ZoneSyncEnabledChanged");
        Mediator.Subscribe<GroupZoneSetEnableState>(this, msg => zoneSyncEnabledChanged.SendMessage(msg.isEnabled));

        RegisterBlocklistIpcs();
        RegisterOverrideListIpcs();
        RegisterPairFilteringIpcs();

        _logger.LogInformation("Started IpcProviderService");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("Stopping IpcProvider Service");

        foreach (var unregister in _unregisterIpcs)
        {
            unregister();
        }
        _unregisterIpcs.Clear();
        Mediator.UnsubscribeAll(this);
        return Task.CompletedTask;
    }

    private string GetCurrentServiceUid()
    {
        return _apiController.IsConnected ? _apiController.UID : string.Empty;
    }

    private Task<bool> SetSendCharacterSelectNameNotifications(bool enabled)
    {
        if (_configService.Current.SendCharacterSelectNameNotifications == enabled)
        {
            return Task.FromResult(true);
        }

        _configService.Current.SendCharacterSelectNameNotifications = enabled;
        Mediator.Publish(new SendCharacterSelectNameNotificationsChangedMessage(enabled));

        // incase this was sent on a framework thread, keep disk I/O off of it
        return Task.Run(() =>
        {
            _configService.Save();

            return true;
        });
    }

    private Task<bool> SetZoneSyncEnabled(bool enabled)
    {
        return _dalamudUtil.RunOnFrameworkThread(() =>
        {
            if (enabled && !_zoneSyncManager.ZoneSyncEnabled && !_zoneSyncManager.UserHasConfirmedWarning)
            {
                return false;
            }

            return _zoneSyncManager.SetZoneSyncEnabled(enabled);
        });
    }

    private string? GetPlayerUidByIndex(int index)
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!_apiController.IsConnected || _dalamudUtil.IsZoning)
        {
            return null;
        }

        return GetPlayerUid(_dalamudUtil.GetCharacterFromObjectTableByIndex(index));
    }

    private async Task<bool> RunForPlayerByName(string playerName, string? world, Func<string, Task<bool>> action)
    {
        if (!_apiController.IsConnected || string.IsNullOrWhiteSpace(playerName))
        {
            return false;
        }

        string? uid = await _dalamudUtil.RunOnFrameworkThread(() => GetPlayerUid(_dalamudUtil.FindUniquePlayerByNameOnFramework(playerName.Trim(), world?.Trim()))).ConfigureAwait(false);

        return uid != null && await action(uid).ConfigureAwait(false);
    }

    private string? GetPlayerUid(ICharacter? character)
    {
        if (character is not IPlayerCharacter || character.Address == nint.Zero)
        {
            return null;
        }

        string ident = _dalamudUtil.GetHashedCIDFromPlayerPointer(character.Address);

        return _pairManager.TryGetPairByIdent(ident, out var pair) && pair is { IsOnline: true } ? pair.UserData.UID : null;
    }

    private List<nint> GetHandledAddresses()
    {
        return _dalamudUtil.GetPlayerAddressesOnFramework(_activeGameObjectHandlers.Select(entry => entry.Key.ContentId));
    }
}
