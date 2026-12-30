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
using PlayerSync.Api;
using PlayerSync.PlayerData.Pairs;
using System.Collections.Concurrent;

namespace MareSynchronos.Interop.Ipc;

public partial class IpcProvider : IHostedService, IMediatorSubscriber, IPlayerSyncApi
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
    private readonly IpcGenericPluginProvider _genericPluginProvider;
    private readonly IpcCallerTweaks _tweaks;
    private IDisposable? _registration;

    public MareMediator Mediator { get; init; }

    public IpcProvider(ILogger<IpcProvider> logger, IDalamudPluginInterface pi,
        CharaDataManager charaDataManager, MareMediator mareMediator, DalamudUtilService dalamudUtil,
        ApiController apiController, PairManager pairManager, PerformanceConfigurationManager performanceConfigurationManager,
        MareConfigService configService, GroupZoneSyncManager zoneSyncManager, IpcGenericPluginProvider genericPluginProvider, IpcCallerTweaks tweaks)
    {
        _logger = logger;
        _pi = pi;
        _charaDataManager = charaDataManager;
        _dalamudUtil = dalamudUtil;
        _apiController = apiController;
        _configService = configService;
        _zoneSyncManager = zoneSyncManager;
        _genericPluginProvider = genericPluginProvider;
        _tweaks = tweaks;
        _pairManager = pairManager;
        _performanceConfigurationManager = performanceConfigurationManager;
        Mediator = mareMediator;

        Mediator.Subscribe<GameObjectHandlerCreatedMessage>(this, (msg) =>
        {
            if (msg.OwnedObject)
            {
                return;
            }
            _activeGameObjectHandlers.TryAdd(msg.GameObjectHandler, 0);
        });
        Mediator.Subscribe<GameObjectHandlerDestroyedMessage>(this, (msg) =>
        {
            if (msg.OwnedObject)
            {
                return;
            }
            _activeGameObjectHandlers.TryRemove(msg.GameObjectHandler, out _);
        });
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting IpcProviderService");

        Mediator.Subscribe<SendCharacterSelectNameNotificationsChangedMessage>(this, msg => SendCharacterSelectNameNotificationsChanged?.Invoke(msg.Enabled));
        Mediator.Subscribe<GroupZoneSetEnableState>(this, msg => ZoneSyncEnabledChanged?.Invoke(msg.isEnabled));

        _registration = PlayerSyncApi.RegisterIpcProvider(this, _pi);
        RegisterTweaksIpcs();
        RegisterLegacyIpcs(); // MareSynchronos

        _logger.LogInformation("Started IpcProviderService");

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("Stopping IpcProvider Service");

        UnregisterTweaksIpcs();
        _registration?.Dispose();
        _registration = null;
        foreach (var gate in _legacyIpcs)
        {
            gate.UnregisterFunc();
        }
        _legacyIpcs = [];
        _callerGates.Clear();

        Mediator.UnsubscribeAll(this);

        return Task.CompletedTask;
    }

    public ApiRevision GetPluginApiRevision() => PlayerSyncApi.LibraryApiRevision;

    public string GetCurrentCharacterUid() => _apiController.UID;

    public bool IsServiceConnected() => _apiController.IsConnected;

    public bool GetSendCharacterSelectNameNotifications() => _configService.Current.SendCharacterSelectNameNotifications;

    public bool GetZoneSyncEnabled() => _zoneSyncManager.ZoneSyncEnabled;

    public event Action<bool>? SendCharacterSelectNameNotificationsChanged;
    public event Action<bool>? ZoneSyncEnabledChanged;

    public Task<bool> SetSendCharacterSelectNameNotifications(bool enabled)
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

    public Task<bool> SetZoneSyncEnabled(bool enabled)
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

    public List<nint> GetHandledAddresses()
    {
        return _dalamudUtil.GetPlayerAddressesOnFramework(_activeGameObjectHandlers.Select(entry => entry.Key.ContentId));
    }
}