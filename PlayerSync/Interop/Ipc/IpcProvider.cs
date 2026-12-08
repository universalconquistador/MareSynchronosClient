using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using MareSynchronos.API.Data;
using MareSynchronos.Services.Configuration;
using MareSynchronos.PlayerData.Handlers;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using MareSynchronos.WebAPI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace MareSynchronos.Interop.Ipc;

public partial class IpcProvider : IHostedService, IMediatorSubscriber
{
    private readonly ILogger<IpcProvider> _logger;
    private readonly IDalamudPluginInterface _pi;
    private readonly CharaDataManager _charaDataManager;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly ApiController _apiController;
    private readonly PairManager _pairManager;
    private readonly PerformanceConfigurationManager _performanceConfigurationManager;
    private ICallGateProvider<string, IGameObject, bool>? _loadFileProvider;
    private ICallGateProvider<string, IGameObject, bool>? _loadFilePSProvider;
    private ICallGateProvider<string, IGameObject, Task<bool>>? _loadFileAsyncProvider;
    private ICallGateProvider<string, IGameObject, Task<bool>>? _loadFileAsyncPSProvider;
    private ICallGateProvider<List<nint>>? _handledGameAddresses;
    private ICallGateProvider<List<nint>>? _handledGameAddressesPS;
    private ICallGateProvider<string[]?>? _blocklistUidsProvider;
    private ICallGateProvider<string, Task<bool>>? _addToBlocklistByUidProvider;
    private ICallGateProvider<int, Task<bool>>? _addToBlocklistByObjectTableIndexProvider;
    private ICallGateProvider<string, string?, Task<bool>>? _addToBlocklistByPlayerNameProvider;
    private ICallGateProvider<string>? _currentServiceUidProvider;
    private ICallGateProvider<bool>? _isServiceConnectedProvider;
    private readonly ConcurrentDictionary<GameObjectHandler, byte> _activeGameObjectHandlers = [];

    public MareMediator Mediator { get; init; }

    public IpcProvider(ILogger<IpcProvider> logger, IDalamudPluginInterface pi,
        CharaDataManager charaDataManager, MareMediator mareMediator, DalamudUtilService dalamudUtil,
        ApiController apiController, PairManager pairManager, PerformanceConfigurationManager performanceConfigurationManager)
    {
        _logger = logger;
        _pi = pi;
        _charaDataManager = charaDataManager;
        _dalamudUtil = dalamudUtil;
        _apiController = apiController;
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
        _loadFileProvider = _pi.GetIpcProvider<string, IGameObject, bool>("MareSynchronos.LoadMcdf");
        _loadFileProvider.RegisterFunc(LoadMcdf);
        _loadFilePSProvider = _pi.GetIpcProvider<string, IGameObject, bool>("PlayerSync.LoadMcdf");
        _loadFilePSProvider.RegisterFunc(LoadMcdf);
        _loadFileAsyncProvider = _pi.GetIpcProvider<string, IGameObject, Task<bool>>("MareSynchronos.LoadMcdfAsync");
        _loadFileAsyncProvider.RegisterFunc(LoadMcdfAsync);
        _loadFileAsyncPSProvider = _pi.GetIpcProvider<string, IGameObject, Task<bool>>("PlayerSync.LoadMcdfAsync");
        _loadFileAsyncPSProvider.RegisterFunc(LoadMcdfAsync);
        _handledGameAddresses = _pi.GetIpcProvider<List<nint>>("MareSynchronos.GetHandledAddresses");
        _handledGameAddresses.RegisterFunc(GetHandledAddresses);
        _handledGameAddressesPS = _pi.GetIpcProvider<List<nint>>("PlayerSync.GetHandledAddresses");
        _handledGameAddressesPS.RegisterFunc(GetHandledAddresses);
        _blocklistUidsProvider = _pi.GetIpcProvider<string[]?>("PlayerSync.GetBlocklistUids");
        _blocklistUidsProvider.RegisterFunc(GetBlocklistUids);
        _addToBlocklistByUidProvider = _pi.GetIpcProvider<string, Task<bool>>("PlayerSync.AddToBlocklistByUid");
        _addToBlocklistByUidProvider.RegisterFunc(AddToBlocklistByUid);
        _addToBlocklistByObjectTableIndexProvider = _pi.GetIpcProvider<int, Task<bool>>("PlayerSync.AddToBlocklistByObjectTableIndex");
        _addToBlocklistByObjectTableIndexProvider.RegisterFunc(AddToBlocklistByObjectTableIndex);
        _addToBlocklistByPlayerNameProvider = _pi.GetIpcProvider<string, string?, Task<bool>>("PlayerSync.AddToBlocklistByPlayerName");
        _addToBlocklistByPlayerNameProvider.RegisterFunc(AddToBlocklistByPlayerName);
        _currentServiceUidProvider = _pi.GetIpcProvider<string>("PlayerSync.GetCurrentServiceUid");
        _currentServiceUidProvider.RegisterFunc(GetCurrentServiceUid);
        _isServiceConnectedProvider = _pi.GetIpcProvider<bool>("PlayerSync.IsServiceConnected");
        _isServiceConnectedProvider.RegisterFunc(() => _apiController.IsConnected);
        RegisterOverrideListIpcs();
        _logger.LogInformation("Started IpcProviderService");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("Stopping IpcProvider Service");
        _loadFileProvider?.UnregisterFunc();
        _loadFilePSProvider?.UnregisterFunc();
        _loadFileAsyncProvider?.UnregisterFunc();
        _loadFileAsyncPSProvider?.UnregisterFunc();
        _handledGameAddresses?.UnregisterFunc();
        _handledGameAddressesPS?.UnregisterFunc();
        _blocklistUidsProvider?.UnregisterFunc();
        _addToBlocklistByUidProvider?.UnregisterFunc();
        _addToBlocklistByObjectTableIndexProvider?.UnregisterFunc();
        _addToBlocklistByPlayerNameProvider?.UnregisterFunc();
        _currentServiceUidProvider?.UnregisterFunc();
        _isServiceConnectedProvider?.UnregisterFunc();
        foreach (var unregister in _unregisterOverrideListIpcs)
        {
            unregister();
        }
        _unregisterOverrideListIpcs.Clear();
        Mediator.UnsubscribeAll(this);
        return Task.CompletedTask;
    }

    private string[]? GetBlocklistUids()
    {
        return _apiController.IsConnected ? _apiController.BlockedPairs.Pairs?.Select(pair => pair.User.UID).ToArray() : null;
    }

    private string GetCurrentServiceUid()
    {
        return _apiController.IsConnected ? _apiController.UID : string.Empty;
    }

    private Task<bool> AddToBlocklistByUid(string? uid)
    {
        if (string.IsNullOrWhiteSpace(uid))
        {
            return Task.FromResult(false);
        }

        return _apiController.UserBlockPair(new(new(uid.Trim()), IsBlocked: true));
    }

    private Task<bool> AddToBlocklistByObjectTableIndex(int objectTableIndex)
    {
        if (!_dalamudUtil.IsOnFrameworkThread || !_apiController.IsConnected || _dalamudUtil.IsZoning)
        {
            return Task.FromResult(false);
        }

        return AddToBlocklistByUid(GetPlayerUid(_dalamudUtil.GetCharacterFromObjectTableByIndex(objectTableIndex)));
    }

    private async Task<bool> AddToBlocklistByPlayerName(string playerName, string? world)
    {
        if (!_apiController.IsConnected || string.IsNullOrWhiteSpace(playerName))
        {
            return false;
        }

        string? uid = await _dalamudUtil.RunOnFrameworkThread(() => GetPlayerUid(_dalamudUtil.FindUniquePlayerByNameOnFramework(playerName.Trim(), world?.Trim()))).ConfigureAwait(false);

        return await AddToBlocklistByUid(uid).ConfigureAwait(false);
    }

    private string? GetPlayerUid(ICharacter? character) => GetPlayerUserData(character)?.UID;

    private UserData? GetPlayerUserData(ICharacter? character)
    {
        if (character is not IPlayerCharacter || character.Address == nint.Zero)
        {
            return null;
        }

        string ident = _dalamudUtil.GetHashedCIDFromPlayerPointer(character.Address);

        return _pairManager.TryGetPairByIdent(ident, out var pair) && pair is { IsOnline: true } ? pair.UserData : null;
    }

    private Task<bool> LoadMcdfAsync(string path, IGameObject chara)
    {
        if (!_dalamudUtil.IsOnFrameworkThread || chara is not ICharacter character || !character.IsValid())
        {
            return Task.FromResult(false);
        }
        var actor = _dalamudUtil.GetCharacterFromObjectTableByIndex(character.ObjectIndex);

        if (actor == null)
        {
            return Task.FromResult(false);
        }
        string name = actor.Name.ToString();

        return Task.Run(() => ApplyFileAsync(path, name));
    }

    private bool LoadMcdf(string path, IGameObject chara)
    {
        if (!_dalamudUtil.IsOnFrameworkThread || chara is not ICharacter character || !character.IsValid())
        {
            return false;
        }
        var actor = _dalamudUtil.GetCharacterFromObjectTableByIndex(character.ObjectIndex);
        if (actor == null)
        {
            return false;
        }
        string name = actor.Name.ToString();
        _ = Task.Run(() => ApplyFileAsync(path, name));

        return true;
    }

    private async Task<bool> ApplyFileAsync(string path, string name)
    {
        var header = await _charaDataManager.LoadMcdf(path).ConfigureAwait(false);
        _charaDataManager.McdfApplyToTarget(name, header);

        return true;
    }

    private List<nint> GetHandledAddresses()
    {
        if (!_dalamudUtil.IsOnFrameworkThread)
        {
            return [];
        }

        return _activeGameObjectHandlers.Keys.Select(g => g.GetAddressFromFramework()).Where(address => address != nint.Zero).Distinct().ToList();
    }
}
