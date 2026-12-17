using Dalamud.Utility;
using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.API.Dto;
using MareSynchronos.API.Dto.User;
using MareSynchronos.API.SignalR;
using MareSynchronos.FileCache;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.Configuration;
using MareSynchronos.WebAPI.SignalR;
using MareSynchronos.WebAPI.SignalR.Utils;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using System.Reflection;

namespace MareSynchronos.WebAPI;

#pragma warning disable MA0040
public sealed partial class ApiController : DisposableMediatorSubscriberBase, IMareHubClient
{
    public const string MainServer      = "Player Sync.io (Central Server NA)";
    public const string MainServiceUri  = "wss://sync.playersync.io";

    private readonly DalamudUtilService _dalamudUtil;
    private readonly HubFactory _hubFactory;
    private readonly PairManager _pairManager;
    private readonly PairDataApplicationManager _pairDataApplicationManager;
    private readonly ServerConfigurationManager _serverManager;
    private readonly TokenProvider _tokenProvider;
    private readonly MareConfigService _mareConfigService;
    private readonly GatewayUtils _gatewayUtils;
    private readonly HttpClientProvider _httpClientProvider;
    private readonly FileCacheManager _fileCacheManager;
    private readonly CancellationToken _applicationStopping;
    private CancellationTokenSource _connectionCancellationTokenSource;
    private ConnectionDto? _connectionDto;
    private bool _doNotNotifyOnNextInfo = false;
    private CancellationTokenSource? _healthCheckTokenSource = new();
    private bool _initialized;
    private string? _lastUsedToken;
    private HubConnection? _mareHub;
    private ServerState _serverState;

    public ApiController(ILogger<ApiController> logger, HubFactory hubFactory, DalamudUtilService dalamudUtil,
        PairManager pairManager, PairDataApplicationManager pairDataApplicationManager, ServerConfigurationManager serverManager, MareMediator mediator,
        TokenProvider tokenProvider, MareConfigService mareConfigService, HttpClientProvider httpClientProvider, FileCacheManager fileCacheManager, IHostApplicationLifetime applicationLifetime) : base(logger, mediator)
    {
        _hubFactory = hubFactory;
        _dalamudUtil = dalamudUtil;
        _pairManager = pairManager;
        _pairDataApplicationManager = pairDataApplicationManager;
        _serverManager = serverManager;
        _tokenProvider = tokenProvider;
        _mareConfigService = mareConfigService;
        _connectionCancellationTokenSource = new CancellationTokenSource();
        _gatewayUtils = new(logger);
        _httpClientProvider = httpClientProvider;
        _fileCacheManager = fileCacheManager;
        _applicationStopping = applicationLifetime.ApplicationStopping;

        Mediator.Subscribe<DalamudLoginMessage>(this, (_) => DalamudUtilOnLogIn());
        Mediator.Subscribe<DalamudLogoutMessage>(this, (_) => DalamudUtilOnLogOut());
        Mediator.Subscribe<HubClosedMessage>(this, (msg) => MareHubOnClosed(msg.Exception));
        Mediator.Subscribe<HubReconnectedMessage>(this, (msg) => _ = MareHubOnReconnectedAsync());
        Mediator.Subscribe<HubReconnectingMessage>(this, (msg) => MareHubOnReconnecting(msg.Exception));
        Mediator.Subscribe<CyclePauseMessage>(this, (msg) => _ = CyclePauseAsync(msg.UserData));
        Mediator.Subscribe<PauseMessage>(this, RequestPause);
        Mediator.Subscribe<UnPauseMessage>(this, (msg) => _ = UnPauseAsync(msg.UserData, msg.Notification));
        Mediator.Subscribe<ZoneSwitchEndMessage>(this, (msg) => _ = PauseServerConnection());
        Mediator.Subscribe<ResumeSyncMessage>(this, (msg) => _ = ResumeServerConnection());
        Mediator.Subscribe<MoodlesRemoteMessage>(this, (msg) => _ = SendMoodlesRemoteApply(msg.Address, msg.Data));

        ServerState = ServerState.Offline;

        if (_dalamudUtil.IsLoggedIn)
        {
            DalamudUtilOnLogIn();
        }
    }

    public string AuthFailureMessage { get; private set; } = string.Empty;

    public DateTime? AuthTokenValidUntilUtc => _tokenProvider.CurrentTokenValidUntilUtc;

    public Version CurrentClientVersion => _connectionDto?.CurrentClientVersion ?? new Version(0, 0, 0);

    public DefaultPermissionsDto? DefaultPermissions => _connectionDto?.DefaultPreferredPermissions ?? null;

    public UserPreferencesDto? UserPreferences => _connectionDto?.UserPreferences ?? null;

    public string DisplayName => _connectionDto?.User.AliasOrUID ?? string.Empty;

    public bool IsConnected => ServerState == ServerState.Connected;

    public bool IsCurrentVersion => (Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0)) >= (_connectionDto?.CurrentClientVersion ?? new Version(0, 0, 0, 0));

    public int OnlineUsers => SystemInfoDto.OnlineUsers;

    public bool ServerAlive => ServerState is ServerState.Connected or ServerState.RateLimited or ServerState.Unauthorized or ServerState.Disconnected;

    public ServerInfo ServerInfo => _connectionDto?.ServerInfo ?? new ServerInfo();

    public ServerState ServerState
    {
        get => _serverState;
        private set
        {
            Logger.LogDebug("New ServerState: {value}, prev ServerState: {_serverState}", value, _serverState);
            _serverState = value;
        }
    }

    public SystemInfoDto SystemInfoDto { get; private set; } = new();

    public string UID => _connectionDto?.User.UID ?? string.Empty;
    
    public async Task<bool> CheckClientHealth()
    {
        return await _mareHub!.InvokeAsync<bool>(nameof(CheckClientHealth)).ConfigureAwait(false);
    }

    public bool UserRequestedFullPause { get; set; }
    
    public async Task PauseServerConnection()
    {
        if (!_dalamudUtil.IsSyncPausedByDuty && !_dalamudUtil.IsSyncPausedByPvP) return;
        if (!(ServerState is ServerState.Connected or ServerState.Connecting or ServerState.Reconnecting)) return;

        _serverManager.CurrentServer.FullPause = true;
        _serverManager.Save();

        await CreateConnectionsAsync().ConfigureAwait(false);
    }

    public async Task ResumeServerConnection()
    {
        if (ServerState is ServerState.Connected or ServerState.Connecting or ServerState.Reconnecting) return;
        if (UserRequestedFullPause) return;
        _serverManager.CurrentServer.FullPause = false;
        _serverManager.Save();
        await CreateConnectionsAsync().ConfigureAwait(false);
    }

    public async Task CreateConnectionsAsync()
    {
        if (_applicationStopping.IsCancellationRequested)
        {
            return;
        }

        Logger.LogDebug("CreateConnections called");

        // Check if the server is "paused", meaning we're manually disconnected from the service
        if (_serverManager.CurrentServer?.FullPause ?? true)
        {
            Logger.LogInformation("Not recreating Connection, paused");
            _connectionDto = null;
            await StopConnectionAsync(ServerState.Disconnected).ConfigureAwait(false);
            _connectionCancellationTokenSource?.Cancel();
            return;
        }

        ServerState previosState = ServerState;
        try
        {
            while (!_applicationStopping.IsCancellationRequested)
            {
                var databaseStatus = _fileCacheManager.DatabaseStatus;
                if (databaseStatus.State is DatabaseState.Stopping or DatabaseState.Stopped)
                {
                    return;
                }

                if (databaseStatus.State == DatabaseState.Failed)
                {
                    Logger.LogWarning("Not connecting: the file cache database failed to initialize.");
                    ServerState = ServerState.Disconnected;

                    return;
                }

                if (databaseStatus.IsReady)
                {
                    break;
                }

                var waitingState = databaseStatus.State == DatabaseState.CacheInit ? ServerState.WaitingForCache : ServerState.WaitingForDatabase;
                if (ServerState != waitingState)
                {
                    ServerState = waitingState;
                    Logger.LogTrace("Database is not ready yet, waiting to create server connection...");
                }

                await Task.Delay(250, _applicationStopping).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_applicationStopping.IsCancellationRequested)
        {
            return;
        }

        if (_applicationStopping.IsCancellationRequested)
        {
            return;
        }

        ServerState = previosState;

        var proxyServer = _serverManager.UseServiceGatewayProxy ? !string.IsNullOrWhiteSpace(_serverManager.ServiceGatewayProxyHost) ? _serverManager.CurrentProxyServer : null : null;
        if (proxyServer != null)
        {
            bool isGatewayAvailable = await _gatewayUtils.TryValidateServiceGateway(_serverManager.ServiceGatewayProxyHost, _serverManager.ServiceDomain).ConfigureAwait(false);
            if (!isGatewayAvailable)
            {
                Logger.LogWarning("Auth/files service gateway configured but unavailable! {proxy}", proxyServer);
                Mediator.Publish(new NotificationMessage("Service Gateway Unavailable", "The auth/file service gateway you've selected is unavailable. " +
                    "Change or disable this feature in Settings -> Service -> Connection", NotificationType.Warning));

                proxyServer = null;
            }
            else
            {
                Logger.LogInformation("Using a service gateway for auth/files: {gateway}", proxyServer);
            }
        }
        _httpClientProvider.RecreateHttpClient(proxyServer);

        if (!_serverManager.CurrentServer.UseOAuth2)
        {
            var secretKey = _serverManager.GetSecretKey(out bool multi);
            if (multi)
            {
                Logger.LogWarning("Multiple secret keys for current character");
                _connectionDto = null;
                Mediator.Publish(new NotificationMessage("Multiple Identical Characters detected", "Your Service configuration has multiple characters with the same name and world set up. Delete the duplicates in the character management to be able to connect to PlayerSync.",
                    NotificationType.Error));
                await StopConnectionAsync(ServerState.MultiChara).ConfigureAwait(false);
                _connectionCancellationTokenSource?.Cancel();
                return;
            }

            if (secretKey.IsNullOrEmpty())
            {
                Logger.LogWarning("No secret key set for current character");
                _connectionDto = null;
                await StopConnectionAsync(ServerState.NoSecretKey).ConfigureAwait(false);
                _connectionCancellationTokenSource?.Cancel();
                return;
            }
        }
        else
        {
            var oauth2 = _serverManager.GetOAuth2(out bool multi);
            if (multi)
            {
                Logger.LogWarning("Multiple secret keys for current character");
                _connectionDto = null;
                Mediator.Publish(new NotificationMessage("Multiple Identical Characters detected", "Your Service configuration has multiple characters with the same name and world set up. Delete the duplicates in the character management to be able to connect to PlayerSync.",
                    NotificationType.Error));
                await StopConnectionAsync(ServerState.MultiChara).ConfigureAwait(false);
                _connectionCancellationTokenSource?.Cancel();
                return;
            }

            if (!oauth2.HasValue)
            {
                Logger.LogWarning("No UID/OAuth set for current character");
                _connectionDto = null;
                await StopConnectionAsync(ServerState.OAuthMisconfigured).ConfigureAwait(false);
                _connectionCancellationTokenSource?.Cancel();
                return;
            }

            if (!await _tokenProvider.TryUpdateOAuth2LoginTokenAsync(_serverManager.CurrentServer).ConfigureAwait(false))
            {
                Logger.LogWarning("OAuth2 login token could not be updated");
                _connectionDto = null;
                await StopConnectionAsync(ServerState.OAuthLoginTokenStale).ConfigureAwait(false);
                _connectionCancellationTokenSource?.Cancel();
                return;
            }
        }

        await StopConnectionAsync(ServerState.Disconnected).ConfigureAwait(false);

        Logger.LogInformation("Recreating Connection");
        Mediator.Publish(new EventMessage(new Services.Events.Event(nameof(ApiController), Services.Events.EventSeverity.Informational,
            $"Starting Connection to {_serverManager.CurrentServer.ServerName}")));

        _connectionCancellationTokenSource?.Cancel();
        _connectionCancellationTokenSource?.Dispose();
        _connectionCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(_applicationStopping);
        var token = _connectionCancellationTokenSource.Token;
        while (ServerState is not ServerState.Connected && !token.IsCancellationRequested)
        {
            AuthFailureMessage = string.Empty;

            await StopConnectionAsync(ServerState.Disconnected).ConfigureAwait(false);
            ServerState = ServerState.Connecting;
            int? pairLoad = null;

            try
            {
                Logger.LogDebug("Building connection");

                try
                {
                    _lastUsedToken = await _tokenProvider.GetOrUpdateToken(token).ConfigureAwait(false);
                }
                catch (MareAuthFailureException ex)
                {
                    AuthFailureMessage = ex.Reason;
                    throw new HttpRequestException("Error during authentication", ex, System.Net.HttpStatusCode.Unauthorized);
                }

                while (!await _dalamudUtil.GetIsPlayerPresentAsync().ConfigureAwait(false) && !token.IsCancellationRequested)
                {
                    Logger.LogDebug("Player not loaded in yet, waiting");
                    await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                }

                if (token.IsCancellationRequested) break;

                if (_serverManager.EnableGatewayDiscovery)
                {
                    ServerState = ServerState.Discovering;

                    if (_serverManager.OverrideGatewaySelection)
                    {
                        var gateway = $"wss://{_serverManager.ManualGatewaySelection}.{_serverManager.ServiceDomain}";
                        _serverManager.ActiveServericeUri = gateway;

                        Logger.LogDebug("Using manual gateway: {gateway} for connection.", _serverManager.ActiveServericeUri);
                    }
                    else
                    {
                        Uri? resolvedGateway = null;
                        try
                        {
                            resolvedGateway = await _gatewayUtils.GetServiceGatewayUri(_serverManager.ServiceDomain, token).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            Logger.LogError(ex, "Failed to resolve gateways!");
                        }

                        if (resolvedGateway is null)
                            Logger.LogWarning("Failed to resolve a valid gateway, defaulting to main service URI.");

                        _serverManager.ActiveServericeUri = resolvedGateway?.GetLeftPart(UriPartial.Authority) ?? _serverManager.RealApiUrl;

                        Logger.LogDebug("Using gateway: {gateway} for connetion.", _serverManager.ActiveServericeUri);
                    }

                    ServerState = ServerState.Connecting;
                }

                _mareHub = _hubFactory.GetOrCreate(token);
                pairLoad = await _pairManager.BeginPairLoadAsync().ConfigureAwait(false);
                InitializeApiHooks();

                await _mareHub.StartAsync(token).ConfigureAwait(false);

                _connectionDto = await GetConnectionDto().ConfigureAwait(false);

                ServerState = ServerState.Connected;

                var currentClientVer = Assembly.GetExecutingAssembly().GetName().Version!;

                if (_connectionDto.ServerVersion != IMareHub.ApiVersion)
                {
                    if (_connectionDto.CurrentClientVersion > currentClientVer)
                    {
                        Mediator.Publish(new NotificationMessage("Client incompatible",
                            $"Your client is outdated ({currentClientVer.Major}.{currentClientVer.Minor}.{currentClientVer.Build}), current is: " +
                            $"{_connectionDto.CurrentClientVersion.Major}.{_connectionDto.CurrentClientVersion.Minor}.{_connectionDto.CurrentClientVersion.Build}. " +
                            $"This client version is incompatible and will not be able to connect. Please update your PlayerSync client.",
                            NotificationType.Error));
                    }
                    await StopConnectionAsync(ServerState.VersionMisMatch).ConfigureAwait(false);

                    return;
                }

                //if (_connectionDto.CurrentClientVersion > currentClientVer)
                //{
                //    Mediator.Publish(new NotificationMessage("Client outdated",
                //        $"There is a new PlayerSync client available: " +
                //        $"{_connectionDto.CurrentClientVersion.Major}.{_connectionDto.CurrentClientVersion.Minor}.{_connectionDto.CurrentClientVersion.Build}.",
                //        NotificationType.Warning));
                //}

                if (_dalamudUtil.HasModifiedGameFiles)
                {
                    Logger.LogError("Detected modified game files on connection");
                    if (!_mareConfigService.Current.DebugStopWhining)
                        Mediator.Publish(new NotificationMessage("Modified Game Files detected",
                            "Dalamud is reporting your FFXIV installation has modified game files. Any mods installed through TexTools will produce this message. " +
                            "PlayerSync, Penumbra, and some other plugins assume your FFXIV installation is unmodified in order to work. " +
                            "Synchronization with pairs/shells can break because of this. Exit the game, open XIVLauncher, click the arrow next to Log In " +
                            "and select 'repair game files' to resolve this issue. Afterwards, do not install any mods with TexTools. Your plugin configurations will remain, as will mods enabled in Penumbra.",
                            NotificationType.Error, TimeSpan.FromSeconds(15)));
                }

                if (_dalamudUtil.IsLodEnabled && !_naggedAboutLod)
                {
                    _naggedAboutLod = true;
                    Logger.LogWarning("Model LOD is enabled during connection");
                    if (!_mareConfigService.Current.DebugStopWhining)
                    {
                        Mediator.Publish(new NotificationMessage("Model LOD is enabled",
                            "You have \"Use low-detail models on distant objects (LOD)\" enabled. Having model LOD enabled is known to be a reason to cause " +
                            "random crashes when loading in or rendering modded pairs. Disabling LOD has a very low performance impact. Disable LOD while using PlayerSync: " +
                            "Go to XIV Menu -> System Configuration -> Graphics Settings and disable the model LOD option.", NotificationType.Warning, TimeSpan.FromSeconds(15)));
                    }
                }

                if (_naggedAboutLod && !_dalamudUtil.IsLodEnabled)
                {
                    _naggedAboutLod = false;
                }

                if (_mareConfigService.Current.OverrideCdnTimeZone)
                {
                    Logger.LogInformation("Setting is configured to override the cdn time zone.");
                    if (!_mareConfigService.Current.IgnoreWarningOverrideCdnTimeZone && !_warnCdnOverride)
                    {
                        _warnCdnOverride = true;
                        Mediator.Publish(new NotificationMessage("CDN Time Zone Override", "You have the Debug setting for CDN Time Zone Override enabled. " +
                            "It is recommended not to enable this setting for normal use. To ignore this warning, select the Ignore CDN Override Warning in the debug options.",
                            NotificationType.Warning));
                    }
                }

                if (_serverManager.UseServiceGatewayProxy && !string.IsNullOrWhiteSpace(_serverManager.ServiceGatewayProxyHost) && !_naggedAboutProxy)
                {
                    _naggedAboutProxy = true;
                    Mediator.Publish(new NotificationMessage("Gateway Service Override", "You have the service gateway override enabled for auth/files services. " +
                        "It is not recommended to enable this setting for normal use as it can be slower than a default connection.",
                           NotificationType.Warning));
                }

                if (!await LoadPairsAsync(pairLoad.Value).ConfigureAwait(false))
                {
                    return;
                }

                pairLoad = null;
                Mediator.Publish(new GroupZoneSyncUpdateMessage());
            }
            catch (OperationCanceledException)
            {
                Logger.LogWarning("Connection attempt cancelled");
                return;
            }
            catch (HttpRequestException ex)
            {
                Logger.LogWarning(ex, "HttpRequestException on Connection");

                if (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    await StopConnectionAsync(ServerState.Unauthorized).ConfigureAwait(false);
                    return;
                }

                ServerState = ServerState.Reconnecting;
                Logger.LogInformation("Failed to establish connection, retrying");
                await Task.Delay(TimeSpan.FromSeconds(new Random().Next(5, 20)), token).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                Logger.LogWarning(ex, "InvalidOperationException on connection");
                await StopConnectionAsync(ServerState.Disconnected).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Exception on Connection");
                if (pairLoad.HasValue && ServerState == ServerState.Connected)
                {
                    ServerState = ServerState.Reconnecting;
                }

                Logger.LogInformation("Failed to establish connection, retrying");
                await Task.Delay(TimeSpan.FromSeconds(new Random().Next(5, 20)), token).ConfigureAwait(false);
            }
            finally
            {
                if (pairLoad.HasValue)
                {
                    await _pairManager.CancelPairLoadAsync(pairLoad.Value).ConfigureAwait(false);
                }
            }
        }
    }

    private bool _naggedAboutLod = false;
    private bool _warnCdnOverride = false;
    private bool _naggedAboutProxy = false;

    public Task CyclePauseAsync(UserData userData)
    {
        CancellationTokenSource cts = new();
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        _ = Task.Run(async () =>
        {
            if (!_pairManager.TryGetPairByUserData(userData, out var pair) || pair is not { IsOnline: true } || pair.UserData != userData)
            {
                return;
            }

            var perm = pair.UserPair.OwnPermissions;
            perm.SetPaused(paused: true);
            await UserSetPairPermissions(new UserPermissionsDto(userData, perm)).ConfigureAwait(false);
            // wait until it's changed
            while (pair.UserPair!.OwnPermissions != perm)
            {
                await Task.Delay(250, cts.Token).ConfigureAwait(false);
                Logger.LogTrace("Waiting for permissions change for {data}", userData);
            }
            // This works around the condition where we may cycle someone's IsVisible state before the visibility loop can catch it.
            // Basically if you have low latency to the server and the server is too fast, you can "skip" the proper behavior
            await Task.Delay(1000, cts.Token).ConfigureAwait(false);
            perm.SetPaused(paused: false);
            await UserSetPairPermissions(new UserPermissionsDto(userData, perm)).ConfigureAwait(false);
        }, cts.Token).ContinueWith((t) => cts.Dispose());

        return Task.CompletedTask;
    }

    private void RequestPause(PauseMessage request)
    {
        var isTimed = request.PauseDuration != null && request.PauseDuration != PauseDuration.Indefinitely;
        if ((request.Reason is PauseReason.Manual or PauseReason.Permanent) && _mareConfigService.Current.OpenPopupOnPause && (!isTimed || _mareConfigService.Current.AddNotesForTimedPauses))
        {
            Mediator.Publish(new OpenPauseUserPopupMessage(request));

            return;
        }

        _ = PauseAsync(request);
    }

    public async Task PauseAsync(PauseMessage request, string pauseNote = "")
    {
        var userData = request.UserData;
        var reason = request.Reason;
        var pauseDuration = request.PauseDuration;
        Logger.LogTrace("{methodName} {userData} {reason} {pauseDuration}", nameof(PauseAsync), userData, reason, pauseDuration);

        var uid = userData.UID;
        var pair = _pairManager.GetPairByUID(userData.UID);
        if (pair == null) // we don't actually have a pair for this user
        {
            Logger.LogWarning("Called to pause pair but UID not found: {uid}", uid);

            return;
        }

        var perm = request.Permissions ?? pair.UserPair!.OwnPermissions;
        perm.SetPaused(paused: true);
        // Sticky permissions preserve the pause across Syncshell permission changes.
        if (reason == PauseReason.Permanent || request.SetSticky)
        {
            perm.SetSticky(sticky: true);
        }

        await UserSetPairPermissions(new UserPermissionsDto(userData, perm)).ConfigureAwait(false);

        lock (_blockedPairsLock)
        {
            if (_pairManager.GetPairByUID(uid) != pair)
            {
                return;
            }

            _serverManager.SetPauseReasonForUid(uid, reason, pauseNote: pauseNote);
            if (reason != PauseReason.Permanent && pauseDuration != null && pauseDuration != PauseDuration.Indefinitely)
            {
                _serverManager.SetPauseTimeoutForUid(uid, pauseDuration.Value);
            }
            else if (reason is PauseReason.Manual or PauseReason.Permanent)
            {
                _serverManager.RemovePendingPauseForUid(uid);
            }
        }

        request.OnPaused?.Invoke();
    }

    public async Task UnPauseAsync(UserData userData, bool notification = false)
    {
        Logger.LogTrace("{methodName} {userData} {notification}", nameof(UnPauseAsync), userData, notification);

        var uid = userData.UID;
        if (notification && (!_serverManager.GetPendingPausedPairUIDs().TryGetValue(uid, out var pausedUntil) || pausedUntil > DateTimeOffset.UtcNow))
        {
            return;
        }

        var pair = _pairManager.GetPairByUID(uid);
        if (pair == null)
        {
            Logger.LogWarning("Called to unpause pair but UID not found: {uid}", uid);
            _serverManager.RemovePauseReasonForUid(uid);
            _serverManager.RemovePendingPauseForUid(uid);

            return;
        }

        var perm = pair.UserPair!.OwnPermissions;
        perm.SetPaused(paused: false);
        await UserSetPairPermissions(new UserPermissionsDto(userData, perm)).ConfigureAwait(false);

        if (notification)
        {
            Mediator.Publish(new NotificationMessage("Auto Unpause", $"Auto unpausing UID/Alias: {pair.UserData.AliasOrUID}", NotificationType.Info));
        }
    }

    public Task<ConnectionDto> GetConnectionDto() => GetConnectionDtoAsync(true);

    public async Task<ConnectionDto> GetConnectionDtoAsync(bool publishConnected)
    {
        var connectionToken = _connectionCancellationTokenSource.Token;
        var serviceUrl = _serverManager.RealApiUrl;
        var dto = await _mareHub!.InvokeAsync<ConnectionDto>(nameof(GetConnectionDto)).ConfigureAwait(false);
        lock (_blockedPairsLock)
        {
            _blockedPairs = null;
            _blockedPairsUnavailable = false;
            _blockedPairsListTask = null;
        }

        if (!connectionToken.IsCancellationRequested)
        {
            _termsOfServiceRequest = FetchTermsOfServiceAsync(serviceUrl, connectionToken);
            _motdRequest = FetchMotdAsync(serviceUrl, connectionToken);
        }

        if (publishConnected)
        {
            Mediator.Publish(new ConnectedMessage(dto));
        }

        return dto;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        _healthCheckTokenSource?.Cancel();
        _ = Task.Run(async () => await StopConnectionAsync(ServerState.Disconnected).ConfigureAwait(false));
        _connectionCancellationTokenSource?.Cancel();
    }

    private static Uri GetServiceDocumentUri(string serviceUrl, string documentPath)
    {
        var endpoint = new UriBuilder(serviceUrl);
        endpoint.Scheme = endpoint.Scheme switch
        {
            "ws" => Uri.UriSchemeHttp,
            "wss" => Uri.UriSchemeHttps,
            _ => endpoint.Scheme,
        };
        endpoint.Path = endpoint.Path.TrimEnd('/') + "/" + documentPath;
        endpoint.Query = string.Empty;
        endpoint.Fragment = string.Empty;
        return endpoint.Uri;
    }

    private async Task ClientHealthCheckAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _mareHub != null)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            Logger.LogDebug("Checking Client Health State");

            bool requireReconnect = await RefreshTokenAsync(ct).ConfigureAwait(false);

            if (requireReconnect) break;

            _ = await CheckClientHealth().ConfigureAwait(false);
        }
    }

    private void DalamudUtilOnLogIn()
    {
        var charaName = _dalamudUtil.GetPlayerNameAsync().GetAwaiter().GetResult();
        var worldId = _dalamudUtil.GetHomeWorldIdAsync().GetAwaiter().GetResult();
        var auth = _serverManager.CurrentServer.Authentications.Find(f => string.Equals(f.CharacterName, charaName, StringComparison.Ordinal) && f.WorldId == worldId);
        if (auth?.AutoLogin ?? false)
        {
            Logger.LogInformation("Logging into {chara}", charaName);
            _ = Task.Run(CreateConnectionsAsync);
        }
        else
        {
            Logger.LogInformation("Not logging into {chara}, auto login disabled", charaName);
            _ = Task.Run(async () => await StopConnectionAsync(ServerState.NoAutoLogon).ConfigureAwait(false));
        }
    }

    private void DalamudUtilOnLogOut()
    {
        _ = Task.Run(async () => await StopConnectionAsync(ServerState.Disconnected).ConfigureAwait(false));
        ServerState = ServerState.Offline;
    }

    private void InitializeApiHooks()
    {
        if (_mareHub == null) return;

        Logger.LogDebug("Initializing data");
        OnReceiveServerMessage((sev, msg) => _ = Client_ReceiveServerMessage(sev, msg));
        OnReceivePairingMessage((dto) => _ = Client_ReceivePairingMessage(dto));
        OnUpdateSystemInfo((dto) => _ = Client_UpdateSystemInfo(dto));

        OnUserSendOffline((dto) => _ = Client_UserSendOffline(dto));
        OnUserAddClientPair((dto) => _ = Client_UserAddClientPair(dto));
        OnUserReceiveCharacterData((dto) => _ = Client_UserReceiveCharacterData(dto));
        OnUserRemoveClientPair(dto => _ = Client_UserRemoveClientPair(dto));
        OnUserSendOnline(dto => _ = Client_UserSendOnline(dto));
        OnUserUpdateOtherPairPermissions(dto => _ = Client_UserUpdateOtherPairPermissions(dto));
        OnUserUpdateSelfPairPermissions(dto => _ = Client_UserUpdateSelfPairPermissions(dto));
        OnUserReceiveUploadStatus(dto => _ = Client_UserReceiveUploadStatus(dto));
        OnUserUpdateProfile(dto => _ = Client_UserUpdateProfile(dto));
        OnUserDefaultPermissionUpdate(dto => _ = Client_UserUpdateDefaultPermissions(dto));
        OnUserUpdatePreferences(dto => _ = Client_UserUpdatePreferences(dto));
        OnUpdateUserIndividualPairStatusDto(dto => _ = Client_UpdateUserIndividualPairStatusDto(dto));

        OnGroupChangePermissions((dto) => _ = Client_GroupChangePermissions(dto));
        OnGroupDelete((dto) => _ = Client_GroupDelete(dto));
        OnGroupPairChangeUserInfo((dto) => _ = Client_GroupPairChangeUserInfo(dto));
        OnGroupPairJoined((dto) => _ = Client_GroupPairJoined(dto));
        OnGroupPairLeft((dto) => _ = Client_GroupPairLeft(dto));
        OnGroupSendFullInfo((dto) => _ = Client_GroupSendFullInfo(dto));
        OnGroupSendInfo((dto) => _ = Client_GroupSendInfo(dto));
        OnGroupChangeUserPairPermissions((dto) => _ = Client_GroupChangeUserPairPermissions(dto));

        OnGposeLobbyJoin((dto) => _ = Client_GposeLobbyJoin(dto));
        OnGposeLobbyLeave((dto) => _ = Client_GposeLobbyLeave(dto));
        OnGposeLobbyPushCharacterData((dto) => _ = Client_GposeLobbyPushCharacterData(dto));
        OnGposeLobbyPushPoseData((dto, data) => _ = Client_GposeLobbyPushPoseData(dto, data));
        OnGposeLobbyPushWorldData((dto, data) => _ = Client_GposeLobbyPushWorldData(dto, data));

        OnBroadcastListeningChanged(isListening => _ = Client_BroadcastListeningChanged(isListening));
        OnUpdatePairRequests(dto => _ = Client_UpdatePairRequests(dto));
        OnUpdateGroupInvites(dto => _ = Client_UpdateGroupInvites(dto));
        OnUpdateEmoteSyncUsers(dto => _ = Client_UpdateEmoteSyncUsers(dto));
        OnStartEmoteSyncGroup(dto => _ = Client_StartEmoteSyncGroup(dto));
        OnProcessJsonDataType(dto => _ = Client_ProcessJsonDataType(dto));

        OnStageSubscriptionsChanged((added, removed) => _ = Client_StageSubscriptionsChanged(added, removed));
        OnStageSubscribedContentsChanged((stageId, dto) => _ = Client_StageSubscribedContentsChanged(stageId, dto));
        OnStageSubscribedStateChanged((stageId, dto) => _ = Client_StageSubscribedStateChanged(stageId, dto));

        _healthCheckTokenSource?.Cancel();
        _healthCheckTokenSource?.Dispose();
        _healthCheckTokenSource = new CancellationTokenSource();
        _ = ClientHealthCheckAsync(_healthCheckTokenSource.Token);

        _initialized = true;
    }

    private async Task<bool> LoadPairsAsync(int version)
    {
        var groups = await GroupsGetAll().ConfigureAwait(false);
        var pairs = await UserGetPairedClients().ConfigureAwait(false);
        await RefreshBlockedPairsAsync().ConfigureAwait(false);
        if (!await _pairManager.BeginOnlinePairLoadAsync(version).ConfigureAwait(false))
        {
            return false;
        }

        var online = await UserGetOnlinePairs(null).ConfigureAwait(false);

        return await _pairManager.CompletePairLoadAsync(version, groups, pairs, online).ConfigureAwait(false);
    }

    private void MareHubOnClosed(Exception? arg)
    {
        _healthCheckTokenSource?.Cancel();
        Mediator.Publish(new DisconnectedMessage());
        ServerState = ServerState.Offline;
        if (arg != null)
        {
            Logger.LogWarning(arg, "Connection closed");
        }
        else
        {
            Logger.LogInformation("Connection closed");
        }
    }

    private async Task MareHubOnReconnectedAsync()
    {
        ServerState = ServerState.Reconnecting;
        try
        {
            var pairLoad = await _pairManager.BeginPairLoadAsync().ConfigureAwait(false);
            InitializeApiHooks();
            _connectionDto = await GetConnectionDtoAsync(publishConnected: false).ConfigureAwait(false);
            if (_connectionDto.ServerVersion != IMareHub.ApiVersion)
            {
                await StopConnectionAsync(ServerState.VersionMisMatch).ConfigureAwait(false);

                return;
            }
            ServerState = ServerState.Connected;
            if (!await LoadPairsAsync(pairLoad).ConfigureAwait(false))
            {
                return;
            }

            Mediator.Publish(new GroupZoneSyncUpdateMessage());
            Mediator.Publish(new ConnectedMessage(_connectionDto));
        }
        catch (Exception ex)
        {
            Logger.LogCritical(ex, "Failure to obtain data after reconnection");
            await StopConnectionAsync(ServerState.Disconnected).ConfigureAwait(false);
        }
    }

    private void MareHubOnReconnecting(Exception? arg)
    {
        _doNotNotifyOnNextInfo = true;
        _ = _pairManager.CancelPairLoadAsync();
        _healthCheckTokenSource?.Cancel();
        ServerState = ServerState.Reconnecting;
        Logger.LogWarning(arg, "Connection closed... Reconnecting");
        Mediator.Publish(new EventMessage(new Services.Events.Event(nameof(ApiController), Services.Events.EventSeverity.Warning,
            $"Connection interrupted, reconnecting to {_serverManager.CurrentServer.ServerName}")));

    }

    private async Task<bool> RefreshTokenAsync(CancellationToken ct)
    {
        bool requireReconnect = false;
        try
        {
            var token = await _tokenProvider.GetOrUpdateToken(ct).ConfigureAwait(false);
            if (!string.Equals(token, _lastUsedToken, StringComparison.Ordinal))
            {
                Logger.LogDebug("Reconnecting due to updated token");
                Mediator.Publish(new NotificationMessage("Token Refresh", "Reconnecting with updated auth token...", NotificationType.Token));

                _doNotNotifyOnNextInfo = true;
                await CreateConnectionsAsync().ConfigureAwait(false);
                requireReconnect = true;
            }
        }
        catch (MareAuthFailureException ex)
        {
            AuthFailureMessage = ex.Reason;
            await StopConnectionAsync(ServerState.Unauthorized).ConfigureAwait(false);
            requireReconnect = true;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not refresh token, forcing reconnect");
            _doNotNotifyOnNextInfo = true;
            await CreateConnectionsAsync().ConfigureAwait(false);
            requireReconnect = true;
        }

        return requireReconnect;
    }

    private async Task StopConnectionAsync(ServerState state)
    {
        ServerState = ServerState.Disconnecting;

        Logger.LogInformation("Stopping existing connection");
        await _hubFactory.DisposeHubAsync().ConfigureAwait(false);

        if (_mareHub is not null)
        {
            Mediator.Publish(new EventMessage(new Services.Events.Event(nameof(ApiController), Services.Events.EventSeverity.Informational,
                $"Stopping existing connection to {_serverManager.CurrentServer.ServerName}")));

            _initialized = false;
            _healthCheckTokenSource?.Cancel();
            Mediator.Publish(new DisconnectedMessage());
            _mareHub = null;
            _connectionDto = null;
        }

        ServerState = state;
    }
}
#pragma warning restore MA0040
