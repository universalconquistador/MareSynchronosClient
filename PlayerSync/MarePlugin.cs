using MareSynchronos.FileCache;
using MareSynchronos.MareConfiguration;
using MareSynchronos.PlayerData.Handlers;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.PlayerData.Services;
using MareSynchronos.Services;
using MareSynchronos.Services.EmoteSync;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.Configuration;
using MareSynchronos.WebAPI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PlayerSync.PlayerData.Pairs;
using PlayerSync.Services;
using System.Reflection;

namespace MareSynchronos;

#pragma warning disable S125 // Sections of code should not be commented out
/*                                                                
                                                       RRRRRRRRRRRRRRRRRRRRRRRR                                                        
                                                  RRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRR                                                   
                                             RRRRRRRRRRRRTZZZZRRRRRRRRRRRRZZZVRRRRRRRRRR          RR                                   
                                          RRRRRRRRRZZZRRRRRRRRRRRRRRRRRRRRRRRRRRRRZZRRRRRRR      HRRR                                  
                                       RRRRRRRRZZRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRTZRRRRRR   RRRRR                                 
                                     RRRRRRRZZRRRRRRRRRRRRQRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRZRRRRRRRRRRR                                 
                                   RRRRRRZZRRRRRRRRDHRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRVRRRRZRRRR                                
                                 RRRRRTZRRRRRRRKMRRRRRR                     RRRRRRRRRRRRRRRRRRRRRRRRRRRR                               
                               RRRRRRZRRRRRRDQRRRR                               RRRRRRRRRRRRRRRRRRRRRRRH                              
                             RRRRRRZRRRRRIQRRRR                                     RRRRRRRRRRRRRRRRRRRRR                              
                            RRRRRZRRRRRDRRRR                                          BRRRRRZRRRRRRRRRRRRR                             
                          RRRRRZRRRRRFRRRR                                         RRRRRRZZRRRRRRRRRRRRRRRR                            
                         RRRRRZRRRRFRRRR                                         RRRRRRRRRRRRRRRRRRRRRRRRRR                            
                        RRRRRTRRRDRRRR                                                     DRRRRRRRRRRRRRRRR                           
                       RRRRRRHDDRRRRRRRRRRRRRRRRRRRRRRRRRRR                    ORRRRRRRRRRRRRM   RRRRRRRRRRRQ                          
                      RRRRRRRXZZZZZZZZZZZZZZZZZZZZZZZXVRRRRRRRR            ORRRRRRRRRRRRRRRRRRRRRRO  RRRRRRRR                          
                     RRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRVZZRRRRR         RRRRRZRRRRRRRRRRRRRRRRRRRRR   RRRRRR                         
                     RRRRZRRRRRRZRRRRRRRRRRRRRRRRRRRRRRRRRRRRXRRRRR     KRRRZRRRRRRRRRRRRRRRRRRRRRRRRRRR   RRRR                        
                    RRRRZRRRRRRRZZRRRRRRRRRRRRRRRRRRRRRRRRRRRRRTRRRR   RRRRXRRRRRRRRRRRRRRRRRRRRRRRRRRRRRR   RR                        
                   RRRRZRRRRRRRRZZRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRR  RRRZRRRRRRRRRRRRRRRRRRRRRRRRRRRRRR                              
                   RRRRZRRRRRRRRZZRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRORRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRR                                
                   RRRZRRRRR RRRZZRRRRRRRRRRR          RRRRVRRRRRRRRRRRRRZRRRRRRRRRR       RRRRRRRRRR                                  
                  RRRRZIRRR  RRRZZRRRRRRRRRRR           RRRRRRRRRRRRRRRRRZRRRRRRRRRRR         RRRRRR              RR                   
                  RRRRRRRR   RRRZZRRRRRRRRRRR            RRRXRRRRRRRRRRRRRRRRRRRRRRRRRR         QR                RR                   
                  RRRRRRR    RRRZZRRRRRRRRRRR            RRRZRRRRRRRRR RRRRRRRRRRRRXRRRRRRR                       RRR                  
                  RRRRRRR    RRRZZRRRRRRRRRRR           RRRRRRRRRRRRRR RRRRRRRRRRRRRRRZRRRRRRR                    RRR                  
                  RRRRRR     RRRZZRRRRRRRRRRR         RRRRRZRRRRRRRRRR   RRRRRRRRRRRRRRRRZVRRRRRRQ                RRR                  
                  RRRRR      RRRZZRRRRRRRRRRRRRRRRRRRRRRRZZRRRRRRRRRR     RRRRRRRRRRRRRRRRRRRZRRRRRR              RRRR                 
                  RRRRR      RRRZZRRRRRRRRRRRRRRRRRRRVZZRRRRRRRRRRRRR       RRRRRRRRRRRRRRRRRRRRZRRRRR           RRRRR                 
                  RRRR       RRRZZRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRR          RRRRRRRRRRRRRRRRRRRRZRRRRR         RRRRR                 
                  RRRR       RRRZZRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRR               RRRRRRRRRRRRRRRRRRRZRRRR        RRRRR                 
                  RRR        RRRZZRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRR                   IRRRRRRRRRRRRRRRRRRRRR      RRRRRR                 
                  RRR        RRRZZRRRRRRRRRRRRRRRRRRRRRRRRRRRR                          RRRRRRRRRRRRRRRRRRR     RRRRRR                 
                   RR        RRRZZRRRRRRRRRRRRRRRRRRRRRRRRRR              RR               RRRRRRRRRRRRVRRR    RRRRRRR                 
                   RR        RRRZZRRRRRRRRRRR                           RRRRRR               RRRRRRRRRRRRRR   RRRRRRRR                 
                   RR        RRRZZRRRRRRRRRRR                         RRRRRRRRRR             RRRRRRRRRRRRRR  RRRRRRRRR                 
                             RRRZZRRRRRRRRRRR                        RRRRZRRZRRRRR         BRRRRRRRRRRRRRRR KRRRRRRRR                  
                             RRRZZRRRRRRRRRRR                      RRRRZRRRRRRZRRRRRRRRRRRRRRRRRRRRRRRRRRR RRRRZRRRRR                  
                             RRRZZRRRRRRRRRRR                     RRRRZRRRRRRRRRRZRRRRRRRRRTRRRRRRRRRRRRR RRRRRRRRRR                   
                        R    RRRZZRRRRRRRRRRR                      RRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRHRRRRRRRRRRR                   
                        RRRR RRRZZRRRRRRRRRRR                        RRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRR RRRRRRRRRRR                    
                         RRRRRRRZZRRRRRRRRRRR                          RRRRRRRRRRRRRRRRRRRRRRRRRRRRRRR RRRRRRRRRRR                     
                          RRRRRRRRRRRRRRRRRRR                             RRRRRRRRRRRRRRRRRRRRRRRRRR  RRRRVRRRRRRR                     
                          RRRRZRRRRRRRRRRRRR                                   RRRRRRRRRRRRRRRRR    RRRRRZRRRRRRR                      
                           RRRRRZZTRRRRRRRRRR                                                     RRRRRRZRRRRRRR                       
                            RRRVRRRRZZZRRRRRRRRRRRRRR                                           QRRRRRZRRRRRRR                         
                            RRRRRRRRRRRRRRRZZZRRRRRR                                          RRRRRRRZRRRRRRR                          
                             RRRRRRRRRRRRRRRRIRRR                                           RRRRRRRZRRRRRRRR                           
                              RRRVRRRRRRRRZRRRRRRR                                       RRRRRRRTVRRRRRRRRR                            
                              RRRRZRRRRRRRRRZRRRRRRRR                                 RRRRRRORZRRRRRRRRRR                              
                               RRRRRRRRRRRRRRRRRRRRRRRRRRRR                       RRRRRRRRRZTRRRRRQRRRR                                
                                RRRVRRRRRRRRRRRRRRZRRRRRRRRRRRRRRRRRD   DRRRRRRRRRRRRRRVZRRRRRRORRRRR                                  
                                 RRRRRRRRRRRRRRRRRRRRRZRRRRRRRRRRRRRRRRRRRRRRRRRRRRZZRRRRRRRRHRRRRR                                    
                                 RRRRR  RRRRRRRRRRRRRRRRRRRZZRRRRRRRRRRRRRRRXZZZRRRRRRRRRRHRRRRRR                                      
                                  RRRR     RRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRIRRRRRRR                                        
                                   RR         RRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRRQKRRRRRRRR                                           
                                                  RRRRRRRRRRRQRRRRRRRRRRRRRKHORRRRRRRRRR                                               
                                                       RRRRRRRRRRRRRRRRRRRRRRRRRRRR                                                    
                                                                   DDDD                                                                
*/
#pragma warning restore S125 // Sections of code should not be commented out

public class MarePlugin : MediatorSubscriberBase, IHostedService
{
    private readonly DalamudUtilService _dalamudUtil;
    private readonly MareConfigService _mareConfigService;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private IServiceScope? _runtimeServiceScope;
    private CacheMonitor? _cacheMonitor;
    private readonly ApiController _apiController;
    private readonly PairDataApplicationManager _pairApplications;
    private readonly CharaDataManager _charaData;
    private readonly Lock _launchLock = new();
    private Task _launchTask = Task.CompletedTask;

    public MarePlugin(ILogger<MarePlugin> logger, MareConfigService mareConfigService, ServerConfigurationManager serverConfigurationManager, 
        DalamudUtilService dalamudUtil, IServiceScopeFactory serviceScopeFactory, MareMediator mediator,
        ApiController apiController, PairDataApplicationManager pairApplications, CharaDataManager charaData) : base(logger, mediator)
    {
        _mareConfigService = mareConfigService;
        _serverConfigurationManager = serverConfigurationManager;
        _dalamudUtil = dalamudUtil;
        _serviceScopeFactory = serviceScopeFactory;
        _apiController = apiController;
        _pairApplications = pairApplications;
        _charaData = charaData;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version!;
        Logger.LogInformation("Launching {name} {major}.{minor}.{build}.{revision}", "PlayerSync", version.Major, version.Minor, version.Build, version.Revision);
        Mediator.Publish(new EventMessage(new Services.Events.Event(nameof(MarePlugin), Services.Events.EventSeverity.Informational,
            $"Starting PlayerSync {version.Major}.{version.Minor}.{version.Build}")));

        Mediator.Subscribe<SwitchToMainUiMessage>(this, (msg) => {
            StartLaunch();
            if (!_mareConfigService.Current.HasValidSetup())
            {
                Logger.LogInformation("Setup not valid: AcceptedAgreement={Agreement}, InitialScanComplete={Scan}, CacheFolder='{Cache}'",
                    _mareConfigService.Current.AcceptedAgreement,
                    _mareConfigService.Current.InitialScanComplete,
                    _mareConfigService.Current.CacheFolder);
            }
        });
        Mediator.Subscribe<DalamudLoginMessage>(this, (_) => DalamudUtilOnLogIn());
        Mediator.Subscribe<DalamudLogoutMessage>(this, (_) => DalamudUtilOnLogOut());

        Mediator.StartQueueProcessing();

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        UnsubscribeAll();
        Task launch;
        lock (_launchLock)
        {
            launch = _launchTask;
        }

        try
        {
            await Task.WhenAll(StopCacheMonitorAsync(launch, cancellationToken), _apiController.StopAsync(cancellationToken), 
                _pairApplications.StopAsync(cancellationToken), _charaData.StopAsync(cancellationToken)).ConfigureAwait(false);
        }
        finally
        {
            await _dalamudUtil.RunCleanupAsync(DalamudUtilOnLogOut, cancellationToken).ConfigureAwait(false);
        }

        Logger.LogDebug("Halting PlayerSync Plugin");
    }

    private async Task StopCacheMonitorAsync(Task launch, CancellationToken cancellationToken)
    {
        await launch.ConfigureAwait(false);
        if (_cacheMonitor != null)
        {
            await _cacheMonitor.StopAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void DalamudUtilOnLogIn()
    {
        Logger?.LogDebug("Client login");
        StartLaunch();
    }

    private void StartLaunch()
    {
        lock (_launchLock)
        {
            if (_launchTask.IsCompleted && !_dalamudUtil.ApplicationStopping.IsCancellationRequested)
            {
                _launchTask = Task.Run(WaitForPlayerAndLaunchCharacterManager);
            }
        }
    }

    private void DalamudUtilOnLogOut()
    {
        Logger?.LogDebug("Client logout");
        Interlocked.Exchange(ref _runtimeServiceScope, null)?.Dispose();
    }

    private async Task WaitForPlayerAndLaunchCharacterManager()
    {
        var token = _dalamudUtil.ApplicationStopping;
        try
        {
            while (!await _dalamudUtil.RunOnFrameworkThread(_dalamudUtil.GetIsPlayerPresent, token).ConfigureAwait(false))
            {
                await Task.Delay(100, token).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            Logger?.LogDebug("Launching Managers");

            _runtimeServiceScope?.Dispose();
            _runtimeServiceScope = _serviceScopeFactory.CreateScope();
            _cacheMonitor = _runtimeServiceScope.ServiceProvider.GetRequiredService<CacheMonitor>();
            _runtimeServiceScope.ServiceProvider.GetRequiredService<UiService>();
            _runtimeServiceScope.ServiceProvider.GetRequiredService<CommandManagerService>();
            if (!_mareConfigService.Current.HasValidSetup() || !_serverConfigurationManager.HasValidConfig())
            {
                Mediator.Publish(new SwitchToIntroUiMessage());
                return;
            }
            else if (!_mareConfigService.Current.FirstTimeSetupComplete)
            {
                _mareConfigService.Current.FirstTimeSetupComplete = true;
                _mareConfigService.Save();
            }
            // cache creation resolves the local game objects synchronously
            await _dalamudUtil.RunOnFrameworkThread(() => _runtimeServiceScope.ServiceProvider.GetRequiredService<CacheCreationService>(), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            _runtimeServiceScope.ServiceProvider.GetRequiredService<TransientResourceManager>();
            _runtimeServiceScope.ServiceProvider.GetRequiredService<VisibleUserDataDistributorService>();
            _runtimeServiceScope.ServiceProvider.GetRequiredService<VersionUpdateCheckService>();
            _runtimeServiceScope.ServiceProvider.GetRequiredService<NotificationService>();
            _runtimeServiceScope.ServiceProvider.GetRequiredService<NamePlateManagerService>();
            _runtimeServiceScope.ServiceProvider.GetRequiredService<GroupZoneSyncManager>();
            _runtimeServiceScope.ServiceProvider.GetRequiredService<PairInviteManager>();
            _runtimeServiceScope.ServiceProvider.GetRequiredService<EmoteSyncManagerService>();
            _runtimeServiceScope.ServiceProvider.GetRequiredService<PairContextMenuHandler>();
            _runtimeServiceScope.ServiceProvider.GetRequiredService<JsonDataTypeHandlerService>();
            //_runtimeServiceScope.ServiceProvider.GetRequiredService<PlayerIdleStatusService>();

#if !DEBUG
            if (_mareConfigService.Current.LogLevel != LogLevel.Information)
            {
                Mediator.Publish(new NotificationMessage("Abnormal Log Level",
                    $"Your log level is set to '{_mareConfigService.Current.LogLevel}' which is not recommended for normal usage. Set it to '{LogLevel.Information}' in \"PlayerSync Settings -> Debug\" unless instructed otherwise.",
                    MareConfiguration.Models.NotificationType.Error, TimeSpan.FromSeconds(15000)));
            }
#endif
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || _dalamudUtil.IsGameUnloading)
        {
            Logger?.LogDebug("Cancelled launch during shutdown");
        }
        catch (Exception ex)
        {
            Logger?.LogCritical(ex, "Error during launch of managers");
        }
    }
}
