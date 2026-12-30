using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using MareSynchronos.API.Data;
using MareSynchronos.FileCache;
using MareSynchronos.Interop;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.MareConfiguration;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.Configuration;
using MareSynchronos.UI.ModernUi;
using MareSynchronos.Utils;
using MareSynchronos.WebAPI;
using MareSynchronos.WebAPI.Files;
using MareSynchronos.WebAPI.Files.Models;
using MareSynchronos.WebAPI.SignalR.Utils;
using MareSynchronos.WebAPI.SignalR;
using Microsoft.Extensions.Logging;
using PlayerSync.Api;
using PlayerSync.Interop.Mitigations;
using PlayerSync.PlayerData.Pairs;
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;

namespace MareSynchronos.UI;

public partial class SettingsUi : WindowMediatorSubscriberBase
{
    private const string SettingsWindowId = "###PlayerSyncSettings";
    private readonly ApiController _apiController;
    private readonly CacheMonitor _cacheMonitor;
    private readonly MareConfigService _configService;
    private readonly StageConfigService _stageConfigService;
    private readonly ConcurrentDictionary<DownloadBatchInfo, ConcurrentDictionary<string, FileDownloadStatus>> _currentDownloads = new();
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly HttpClientProvider _httpClientProvider;
    private readonly FileCacheManager _fileCacheManager;
    private readonly FileCompactor _fileCompactor;
    private readonly FileUploadManager _fileTransferManager;
    private readonly FileTransferOrchestrator _fileTransferOrchestrator;
    private readonly IGameConfig _gameConfig;
    private readonly IpcManager _ipcManager;
    private readonly IpcGenericPluginProvider _genericPluginProvider;
    private readonly PairManager _pairManager;
    private readonly PairDataApplicationManager _dataManager;
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly PerformanceConfigurationManager _performanceConfigurationManager;
    private readonly ZoneSyncConfigService _zoneSyncConfigService;
    private readonly GroupZoneSyncManager _zoneSyncManager;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly UiSharedService _uiShared;
    private readonly GatewayUtils _gatewayUtils;
    private readonly IProgress<(int, int, FileCacheEntity)> _validationProgress;
    private readonly IBroadcastManager _broadcastManager;
    private readonly PreloaderService _preloaderService;
    private readonly MitigationsManager _mitigationsManager;
    private (int, int, FileCacheEntity) _currentProgress;
    private bool _deleteAccountPopupModalShown = false;
    private bool _deleteFilesPopupModalShown = false;
    private string _lastTab = string.Empty;
    private readonly UiTheme _theme;
    private UiNav.NavItem<SettingsNav>? _selectedNavItem;

    private bool _readClearCache = false;
    private string? _selectedEntry;
    private string? _selectedHeightEntry;
    private string? _selectedOverrideEntry;
    private string? _selectedOverrideFilterEntry;
    private string _uidToAddForIgnore = string.Empty;
    private string _uidToAddForHeightIgnore = string.Empty;
    private string _uidToAddForOverride = string.Empty;
    private string _uidToAddForOverrideFilter = string.Empty;
    private CancellationTokenSource? _validationCts;
    private Task<List<FileCacheEntity>>? _validationTask;
    private bool _wasOpen = false;
    private int _globalControlCountdown = 0;

    private readonly List<string> _overrideGateways = new(); // sync service
    private readonly List<string> _serviceGateways = new(); // auth/file services
    private readonly object _loadGatewaysLock = new();
    private bool _isLoadingGateways;
    private bool _gatewayLoadRequested;
    private long _nextAuthTokenTitleUpdate;
    private string? _selectedGateway;
    private string? _selectedServicegateway;
    private bool _hasConnectionChanges;
    private bool _originalGatewayValue;
    private bool _originalProxyValue;
    private string _originalProxyHost = string.Empty;

    public SettingsUi(ILogger<SettingsUi> logger,
        UiSharedService uiShared, MareConfigService configService, StageConfigService stageConfigService,
        PairManager pairManager,
        PairDataApplicationManager dataManager,
        ServerConfigurationManager serverConfigurationManager,
        PlayerPerformanceConfigService playerPerformanceConfigService,
        PerformanceConfigurationManager performanceConfigurationManager,
        MareMediator mediator, PerformanceCollectorService performanceCollector,
        ZoneSyncConfigService zoneSyncConfigService,
        GroupZoneSyncManager zoneSyncManager,
        FileUploadManager fileTransferManager,
        FileTransferOrchestrator fileTransferOrchestrator,
        FileCacheManager fileCacheManager,
        FileCompactor fileCompactor, ApiController apiController,
        IGameConfig gameConfig, IpcManager ipcManager, CacheMonitor cacheMonitor,
        IBroadcastManager broadcastManager,
        DalamudUtilService dalamudUtilService, HttpClientProvider httpClientProvider, UiTheme theme,
        PreloaderService preloaderService, MitigationsManager mitigationsManager, IpcGenericPluginProvider genericPluginProvider)
        : base(logger, mediator, "PlayerSync Settings" + SettingsWindowId, performanceCollector)
    {
        _configService = configService;
        _stageConfigService = stageConfigService;
        _pairManager = pairManager;
        _dataManager = dataManager;
        _serverConfigurationManager = serverConfigurationManager;
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _performanceConfigurationManager = performanceConfigurationManager;
        _zoneSyncConfigService = zoneSyncConfigService;
        _zoneSyncManager = zoneSyncManager;
        _performanceCollector = performanceCollector;
        _fileTransferManager = fileTransferManager;
        _fileTransferOrchestrator = fileTransferOrchestrator;
        _fileCacheManager = fileCacheManager;
        _apiController = apiController;
        _gameConfig = gameConfig;
        _ipcManager = ipcManager;
        _genericPluginProvider = genericPluginProvider;
        _cacheMonitor = cacheMonitor;
        _dalamudUtilService = dalamudUtilService;
        _httpClientProvider = httpClientProvider;
        _fileCompactor = fileCompactor;
        _uiShared = uiShared;
        _broadcastManager = broadcastManager;
        _preloaderService = preloaderService;
        _mitigationsManager = mitigationsManager;
        _gatewayUtils = new(logger);
        _theme = theme;

        _originalGatewayValue = _serverConfigurationManager.EnableGatewayDiscovery;
        _originalProxyValue = _serverConfigurationManager.UseServiceGatewayProxy;
        _originalProxyHost = _serverConfigurationManager.ServiceGatewayProxyHost;

        _validationProgress = new Progress<(int, int, FileCacheEntity)>(v => _currentProgress = v);

        AllowClickthrough = false;
        AllowPinning = false;

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(1000, 840),
            MaximumSize = new Vector2(1000, 2000),
        };

        _gameConfig.SystemChanged += OnSystemConfigChanged;
        Mediator.Subscribe<OpenSettingsUiMessage>(this, (_) => Toggle());
        Mediator.Subscribe<SwitchToIntroUiMessage>(this, (_) => IsOpen = false);
        Mediator.Subscribe<CutsceneStartMessage>(this, (_) => UiSharedService_GposeStart());
        Mediator.Subscribe<CutsceneEndMessage>(this, (_) => UiSharedService_GposeEnd());
        Mediator.Subscribe<CharacterDataCreatedMessage>(this, (msg) => LastCreatedCharacterData = msg.CharacterData);
        Mediator.Subscribe<DownloadStartedMessage>(this, (msg) => _currentDownloads[msg.BatchInfo] = msg.DownloadStatus);
        Mediator.Subscribe<DownloadFinishedMessage>(this, (msg) => _currentDownloads.TryRemove(msg.BatchInfo, out _));
        Mediator.Subscribe<ConnectedMessage>(this, (_) =>
        {
            _accountInfo = null;
            _retrieveAccountInfoTask = null;
        });
        Mediator.Subscribe<PenumbraInitializedMessage>(this, (_) => _preloadModsDirty = true);
        Mediator.Subscribe<PenumbraDisposedMessage>(this, (_) => _preloadModsDirty = true);
    }

    public CharacterData? LastCreatedCharacterData { private get; set; }
    private ApiController ApiController => _uiShared.ApiController;

    protected override void Dispose(bool disposing)
    {
        _gameConfig.SystemChanged -= OnSystemConfigChanged;
        base.Dispose(disposing);
    }

    protected override void DrawInternal()
    {
        using var _ = _theme.PushWindowStyle();

        _uiShared.DrawOtherPluginState();

        DrawSettingsContent();
    }

    public override void PreDraw()
    {
        base.PreDraw();

        var now = Environment.TickCount64;
        if (now < _nextAuthTokenTitleUpdate)
        {
            return;
        }

        _nextAuthTokenTitleUpdate = now + 1000; // update every 1000ms
        var validUntil = _apiController.AuthTokenValidUntilUtc;
        var lifetime = validUntil.HasValue ? TimeSpan.FromTicks(Math.Max(0L, validUntil.Value.Ticks - DateTime.UtcNow.Ticks)).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture) : "N/A";
        WindowName = $"PlayerSync Settings | Auth token lifetime: {lifetime}{SettingsWindowId}";
    }

    public override void OnOpen()
    {
        _displayLimitsDirty = true;
        _ipcManager.Tweaks.Refresh();
        _nextAuthTokenTitleUpdate = 0;
        _gatewayLoadRequested = false;
        _uiShared.ResetOAuthTasksState();
        OnOpenTransfers();
    }

    public override void OnClose()
    {
        lock (_loadGatewaysLock)
        {
            _overrideGateways.Clear();
            _serviceGateways.Clear();
        }

        _uiShared.EditTrackerPosition = false;
        _uidToAddForIgnore = string.Empty;
        _uidToAddForHeightIgnore = string.Empty;
        _secretKeysConversionCts = _secretKeysConversionCts.CancelRecreate();
        base.OnClose();
    }

    private enum SettingsNav
    {
        General,
        Pairing,
        Performance,
        Tweaks,
        Viewer,
        Analysis,
        Hub,
        Profile,
        Storage,
        Transfers,
        Service,
        PrivacyAccess,
        Vanity,
        Help,
        Debug,
        About
    }

    private List<(string GroupLabel, IReadOnlyList<UiNav.NavItem<SettingsNav>> Items)>? _navItems;

    private IReadOnlyList<(string GroupLabel, IReadOnlyList<UiNav.NavItem<SettingsNav>> Items)> NavItems => _navItems ??= new()
    {
        ("General", new List<UiNav.NavItem<SettingsNav>>
        {
            new(SettingsNav.General, "Interface", DrawInterfaceSettings, FontAwesomeIcon.Display),
            new(SettingsNav.Pairing, "Sync Settings", DrawSyncSettings, FontAwesomeIcon.Link),
            new(SettingsNav.Performance, "Performance", DrawPerformanceSettings, FontAwesomeIcon.TachometerAlt),
            new(SettingsNav.Tweaks, "Tweaks", () => _ = _ipcManager.Tweaks.OpenSettings(UiSharedService.CtrlPressed()), FontAwesomeIcon.SlidersH) { Shortcut = GetTweaksButton },
        }),
        ("Character", new List<UiNav.NavItem<SettingsNav>>
        {
            new(SettingsNav.Viewer, "Pair Viewer", OpenWindow<PairAnalysisViewerUI>, FontAwesomeIcon.Eye),
            new(SettingsNav.Analysis, "Analysis (Compress Mods)", OpenWindow<DataAnalysisUi>, FontAwesomeIcon.PersonCircleQuestion),
            new(SettingsNav.Hub, "Hub (MCDF/MCDO)", OpenWindow<CharaDataHubUi>, FontAwesomeIcon.Running),
            new(SettingsNav.Profile, "Profile", OpenWindow<EditProfileUi>, FontAwesomeIcon.UserCircle),
        }),
        ("Data", new List<UiNav.NavItem<SettingsNav>>
        {
            new(SettingsNav.Storage, "Storage", DrawStorageSettings, FontAwesomeIcon.Hdd),
            new(SettingsNav.Transfers, "Transfers", DrawTransferSettings, FontAwesomeIcon.ExchangeAlt),
        }),
        ("Service", new List<UiNav.NavItem<SettingsNav>>
        {
            new(SettingsNav.Service, "Service Settings", DrawServiceSettings, FontAwesomeIcon.Server),
            new(SettingsNav.PrivacyAccess, "Privacy & Access", DrawPrivacyAccessSettings, FontAwesomeIcon.UserShield),
            new(SettingsNav.Vanity, "Vanity/Alias", DrawVanitySettings, FontAwesomeIcon.PersonHalfDress),
            new(SettingsNav.About, "About", DrawAboutSettings, FontAwesomeIcon.QuestionCircle),
        }),
        ("Plugin", new List<UiNav.NavItem<SettingsNav>>
        {
            new(SettingsNav.Help, "Troubleshooting", OpenWindow<HelpUi>, FontAwesomeIcon.PersonCircleQuestion),
            new(SettingsNav.Debug, "Debug", DrawDebugSettings, FontAwesomeIcon.Bug),
        }),
    };

    partial void OnOpenTransfers();

    private void DrawSettingsContent()
    {
        if (_apiController.ServerState is ServerState.Connected)
        {
            ImGui.TextUnformatted("Service " + _serverConfigurationManager.CurrentServer!.ServerName + ":");
            ImGui.SameLine();
            ImGui.TextColored(ImGuiColors.ParsedGreen, "Available");
            ImGui.SameLine();
            ImGui.TextUnformatted("(");
            ImGui.SameLine(0);
            ImGui.TextColored(ImGuiColors.ParsedGreen, _apiController.OnlineUsers.ToString(CultureInfo.InvariantCulture));
            ImGui.SameLine(0);
            ImGui.TextUnformatted("Users Online");
            ImGui.SameLine(0);
            ImGui.TextUnformatted(")");
            ImGui.SameLine(0);
            string connection = _serverConfigurationManager.CurrentApiUrl.Replace("wss://", "").Replace("gw-", "");
            ImGui.TextUnformatted($"Connected via {connection}");
        }
        else
        {
            ImGui.TextUnformatted("Service:");
            ImGui.SameLine();
            ImGui.TextColored(ImGuiColors.DalamudRed, "Unavailable");
        }

        Ui.AddVerticalSpace(2);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Community and Support:");
        ImGui.SameLine();
        if (ImGui.Button("PlayerSync Discord"))
        {
            Util.OpenLink("https://discord.gg/BzaqbfFFmn");
        }

        ImGuiHelpers.ScaledDummy(5);

        // we could have 'out' the selected item, but it was messy to keep state in ImGui when we wanted to be able to "link" to other windows
        _selectedNavItem = UiNav.DrawSidebar(_theme, "Settings", NavItems, _selectedNavItem, widthPx: 240f, iconFont: _uiShared.IconFont, scrollable: true);

        var panePad = UiScale.ScaledFloat(_theme.PanelPad);
        var paneGap = UiScale.ScaledFloat(_theme.PanelGap);

        ImGui.SameLine(0, paneGap);
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(panePad, panePad));
        using var pane = ImRaii.Child("##settings-pane", new Vector2(0, 0), false);
        Ui.AddVerticalSpace(2);

        try
        {
            _selectedNavItem.NavAction.Invoke();
        }
        catch { }
        
    }

    private void DrawUidOverrides(PairOverrideList list, string title, string description, ref string input, ref string? selectedUid)
    {
        using var id = ImRaii.PushId((int)list);
        var (uid, add) = _uiShared.DrawListEditorControls(title, description, "UID or vanity ID", 20, ref input, ref selectedUid);
        if (uid != null)
        {
            _performanceConfigurationManager.ChangeOverride(list, new(uid), add);
        }

        UiSharedService.DrawListEntries(_performanceConfigurationManager.GetOverrides(list), ref selectedUid);
    }

    private static bool InputColorPicker(string label, ref SeStringTextColors colors, bool drawDtr = false, bool showGlow = true)
    {
        using var id = ImRaii.PushId(label);
        var innerSpacing = ImGui.GetStyle().ItemInnerSpacing.X;
        var foregroundColor = ConvertColor(colors.Foreground);
        var glowColor = ConvertColor(colors.Glow);

        var ret = ImGui.ColorEdit3("###foreground", ref foregroundColor, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel | ImGuiColorEditFlags.Uint8);

        if (ImGui.IsItemHovered() && drawDtr)
            ImGui.SetTooltip("Foreground Color - Set to pure black (#000000) to use the default color");

        if (showGlow)
        {
            ImGui.SameLine(0.0f, innerSpacing);
            ret |= ImGui.ColorEdit3("###glow", ref glowColor, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel | ImGuiColorEditFlags.Uint8);
            if (ImGui.IsItemHovered() && drawDtr)
                ImGui.SetTooltip("Glow Color - Set to pure black (#000000) to use the default color");
        }

        ImGui.SameLine(0.0f, innerSpacing);
        ImGui.TextUnformatted(label);

        if (ret)
            colors = new(ConvertBackColor(foregroundColor), showGlow ? ConvertBackColor(glowColor) : colors.Glow);

        return ret;

        static Vector3 ConvertColor(uint color)
            => unchecked(new((byte)color / 255.0f, (byte)(color >> 8) / 255.0f, (byte)(color >> 16) / 255.0f));

        static uint ConvertBackColor(Vector3 color)
            => byte.CreateSaturating(color.X * 255.0f) | ((uint)byte.CreateSaturating(color.Y * 255.0f) << 8) | ((uint)byte.CreateSaturating(color.Z * 255.0f) << 16);
    }

    private void UiSharedService_GposeStart()
    {
        if (_dalamudUtilService.IsBoundByDuty) return; // make this better
        _wasOpen = IsOpen;
        IsOpen = false;
    }

    private void UiSharedService_GposeEnd()
    {
        if (_dalamudUtilService.IsBoundByDuty) return; // make this betters
        IsOpen = _wasOpen;
    }

    private void OpenWindow<TWindow>() where TWindow : WindowMediatorSubscriberBase
    {
        _selectedNavItem = null;
        Mediator.Publish(new UiOpenMessage(typeof(TWindow)));
        IsOpen = false;
    }

    private static int FeetInchesToCm(int feet, int inches)
    {
        int totalInches = feet * 12 + inches;
        return (int)Math.Round(totalInches * 2.54f);
    }

    private static void CmToFeetInches(int cm, out int feet, out int inches)
    {
        int totalInches = (int)Math.Round(cm / 2.54f);
        if (totalInches < 0) totalInches = 0;

        feet = totalInches / 12;
        inches = totalInches % 12;
    }

    private async Task GlobalControlCountdown(int countdown)
    {
        _globalControlCountdown = countdown;
        while (_globalControlCountdown > 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            _globalControlCountdown--;
        }
        if (_globalControlCountdown < 0)
        {
            _globalControlCountdown = 0;
        }
    }

    private void LoadGateways()
    {
        if (!(_serverConfigurationManager.OverrideGatewaySelection ||  _serverConfigurationManager.UseServiceGatewayProxy))
            return;

        if (_gatewayLoadRequested || _isLoadingGateways)
            return;

        _gatewayLoadRequested = true;
        _ = LoadGatewaysAsync();
    }

    private async Task LoadGatewaysAsync()
    {
        if (_isLoadingGateways)
            return;

        _isLoadingGateways = true;

        try
        {
            List<string> gateways = await _gatewayUtils.GetListOfServiceGatewaysByServiceType(_serverConfigurationManager.ServiceDomain, ServiceType.Gateway).ConfigureAwait(false);
            List<string> proxies = await _gatewayUtils.GetListOfServiceGatewaysByServiceType(_serverConfigurationManager.ServiceDomain, ServiceType.Proxy).ConfigureAwait(false);

            lock (_loadGatewaysLock)
            {
                _overrideGateways.Clear();
                _overrideGateways.AddRange(gateways);

                _serviceGateways.Clear();
                _serviceGateways.AddRange(proxies);
                _serviceGateways.Sort(StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load service gateways");
        }
        finally
        {
            _isLoadingGateways = false;
        }
    }
}
