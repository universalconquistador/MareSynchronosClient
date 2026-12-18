using MareSynchronos.API.Data.Enum;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.API.Dto;
using MareSynchronos.API.Dto.CharaData;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Configurations;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Utils;
using MareSynchronos.WebAPI;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TerritoryTools;

namespace PlayerSync.PlayerData.Pairs;

public class GroupZoneSyncManager : DisposableMediatorSubscriberBase, IHostedService
{
    private readonly ILogger<GroupZoneSyncManager> _logger;
    private readonly ApiController _apiController;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly ZoneSyncConfigService _zoneSyncConfigService;
    private readonly PairManager _pairManager;
    private readonly ConfigurationMigrator _configurationMigrator;
    private DefaultPermissionsDto _ownPermissions = null!;
    private readonly object _zoneSyncLock = new();
    private CancellationTokenSource? _zoneSyncCts;
    private long? _zoneJoinDueTick;
    private volatile string? _characterKey;

    public GroupZoneSyncManager(ILogger<GroupZoneSyncManager> logger, MareMediator mediator,
            ApiController apiController,
            DalamudUtilService dalamudUtilService,
            ZoneSyncConfigService zoneSyncConfigService,
            PairManager pairManager, ConfigurationMigrator configurationMigrator)
            : base(logger, mediator)
    {
        _logger = logger;
        _apiController = apiController;
        _dalamudUtilService = dalamudUtilService;
        _zoneSyncConfigService = zoneSyncConfigService;
        _pairManager = pairManager;
        _configurationMigrator = configurationMigrator;
        _ownPermissions = _apiController.DefaultPermissions.DeepClone()!;
    }

    public bool HasCharacter => _characterKey != null;
    public bool UserHasConfirmedWarning => _zoneSyncConfigService.Current.UserHasConfirmedWarning;
    public bool ZoneSyncEnabled
    {
        get
        {
            var config = _zoneSyncConfigService.Current;

            return _characterKey is { } key && config.ZoneSyncEnabledPerCharacter.GetValueOrDefault(key, config.EnableGroupZoneSyncJoining);
        }
    }

    public bool SetZoneSyncEnabled(bool enabled, bool confirmWarning = false)
    {
        if (_characterKey is not { } key)
        {
            return false;
        }

        if (enabled == ZoneSyncEnabled)
        {
            return true;
        }

        var config = _zoneSyncConfigService.Current;
        config.UserHasConfirmedWarning |= confirmWarning;
        config.ZoneSyncEnabledPerCharacter[key] = enabled;
        _zoneSyncConfigService.Save();
        Mediator.Publish(new GroupZoneSetEnableState(enabled));

        return true;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("ZoneSync manger started.");

        Mediator.Subscribe<DalamudLoginMessage>(this, (__) => _ = _dalamudUtilService.RunOnFrameworkThread(InitializeCharacter));
        Mediator.Subscribe<DalamudLogoutMessage>(this, _ => _characterKey = null);
        Mediator.Subscribe<DisconnectedMessage>(this, msg => _ = CancelPendingZoneSync());
        Mediator.Subscribe<ZoneSwitchStartMessage>(this, msg => _ = CancelPendingZoneSync());
        Mediator.Subscribe<ZoneSwitchEndMessage>(this, (__) => ScheduleGroupZoneSync());
        Mediator.Subscribe<GroupZoneSetEnableState>(this, (msg) => _ = GroupZoneJoinEnabled(msg.isEnabled));
        Mediator.Subscribe<GroupZoneSyncUpdateMessage>(this, (__) => ScheduleGroupZoneSync());

        return _dalamudUtilService.RunOnFrameworkThread(InitializeCharacter);
    }

    private void InitializeCharacter()
    {
        var cid = _dalamudUtilService.GetCID();
        if (cid == 0)
        {
            return;
        }

        var key = $"cid:{cid}";
        if (_characterKey == key)
        {
            return;
        }

        _configurationMigrator.MigrateZoneSyncCharacter(_dalamudUtilService.GetPlayerName(), _dalamudUtilService.GetHomeWorldId(), key);
        _characterKey = key;
        ScheduleGroupZoneSync();
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("ZoneSync manger stopped.");

        return CancelPendingZoneSync();
    }

    public void ScheduleGroupZoneSync(bool preferencesChanged = false)
    {
        if (!_apiController.IsConnected || !ZoneSyncEnabled)
        {
            return;
        }

        var newCts = CancellationTokenSource.CreateLinkedTokenSource(_dalamudUtilService.ApplicationStopping);
        CancellationTokenSource? oldCts;

        lock (_zoneSyncLock)
        {
            long now = Environment.TickCount64;
            if (!preferencesChanged)
            {
                _zoneJoinDueTick = now + _zoneSyncConfigService.Current.ZoneJoinDelayTime * 1000L;
            }

            long delayMs = Math.Max(_zoneJoinDueTick.GetValueOrDefault(now) - now, preferencesChanged ? 5000 : 0);
            oldCts = _zoneSyncCts;
            _zoneSyncCts = newCts;
            _ = DebouncedSendAsync(TimeSpan.FromMilliseconds(delayMs), _zoneJoinDueTick == null, newCts.Token);
        }

        oldCts?.Cancel();
        oldCts?.Dispose();
    }

    private Task CancelPendingZoneSync()
    {
        lock (_zoneSyncLock)
        {
            _zoneJoinDueTick = null;

            return _zoneSyncCts?.CancelAsync() ?? Task.CompletedTask;
        }
    }

    private async Task DebouncedSendAsync(TimeSpan delay, bool preferencesOnly, CancellationToken token)
    {
        try
        {
            _logger.LogDebug("Checking ZoneSync membership in {seconds}s.", delay.TotalSeconds);
            await Task.Delay(delay, token).ConfigureAwait(false);
            await SendGroupZoneSyncInfo(preferencesOnly, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("SendGroupZoneSyncInfo reset before timer expired.");
        }
        finally
        {
            lock (_zoneSyncLock)
            {
                if (_zoneSyncCts == null || token == _zoneSyncCts.Token)
                {
                    _zoneSyncCts?.Dispose();
                    _zoneSyncCts = null;
                    _zoneJoinDueTick = null;
                }
            }
        }
    }

    private bool IsZoneAllowed(ZoneSyncConfig config, LocationInfo location, (uint TerritoryId, uint IntendedUse, uint RegionId) area, bool isDuty, bool isPvp)
    {
        if (TerritoryStaticMap.IsTerritoryForbidden(location.TerritoryId) != false || config.DisabledWorldIds.Contains(location.ServerId)
            || (!config.DisabledDataCenterIds.IsEmpty && config.DisabledDataCenterIds.Contains(_dalamudUtilService.GetZoneSyncDataCenterId(location.ServerId))))
        {
            return false;
        }

        if (!config.BlockedTerritoryIds.IsEmpty)
        {
            bool Blocked(uint id)
            {
                return config.BlockedTerritoryIds.Contains(id) || config.BlockedTerritoryIds.Overlaps(_dalamudUtilService.ZoneSyncZones[_dalamudUtilService.GetZoneSyncName(id)]);
            }

            if (Blocked(location.TerritoryId) || (area.TerritoryId != location.TerritoryId && Blocked(area.TerritoryId)))
            {
                return false;
            }
        }

        if (TerritoryStaticMap.IsTown(location.TerritoryId))
        {
            return config.EnableTownSync && !config.DisabledTownIds.Contains(location.TerritoryId);
        }

        // Wards and their interiors share a region, even when the interior has its own territory ID
        if (location.WardId != 0 || area.IntendedUse is 13 or 14)
        {
            return config.EnableResidentialSync && !config.DisabledResidentialRegionIds.Contains(area.RegionId);
        }

        // PvP also sets BoundByDuty, keep its settings independent of Dungeons
        if (isPvp)
        {
            if (!config.EnablePvpSync)
            {
                return false;
            }

            return area.IntendedUse switch
            {
                18 => config.EnableFrontlineSync,
                39 => config.EnableRivalWingsSync,
                28 or 37 => location.TerritoryId == 149 || config.EnableCrystallineConflictSync, // The Feasting Grounds also uses 28
                _ => true
            };
        }

        return isDuty ? config.EnableDungeonSync : config.EnableFieldSync;
    }

    /// <summary>
    /// Send the users current world and location information to join a zone sync
    /// </summary>
    /// <returns></returns>
    private async Task SendGroupZoneSyncInfo(bool preferencesOnly, CancellationToken token)
    {
        if (!_apiController.IsConnected || !ZoneSyncEnabled)
        {
            return;
        }

        var (ownLocation, instance, area, isDuty, isPvp) = await _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            var location = _dalamudUtilService.GetMapData();

            return (location, _dalamudUtilService.GetZoneId(), _dalamudUtilService.GetZoneSyncArea(location.TerritoryId), _dalamudUtilService.IsBoundByDuty, _dalamudUtilService.IsPvPExcludingDen);
        }, token).ConfigureAwait(false);

        token.ThrowIfCancellationRequested();
        if (!IsZoneAllowed(_zoneSyncConfigService.Current, ownLocation, area, isDuty, isPvp))
        {
            _logger.LogDebug("ZoneSync is not allowed in territory {territory} on world {world}.", ownLocation.TerritoryId, ownLocation.ServerId);
            await GroupZoneLeaveAll().ConfigureAwait(false);

            return;
        }

        if (preferencesOnly && _pairManager.Groups.Values.Any(group => group.PublicData.IsZoneSync))
        {
            return;
        }

        // Check world preferences before replacing the current world with the duty data center.
        bool instanceBound = isDuty || isPvp;
        if (instance > 0 || instanceBound)
        {
            ownLocation.RoomId = instance;
        }

        if (instanceBound)
        {
            if (_dalamudUtilService.GetDataCenterIdForWorld((ushort)ownLocation.ServerId) is not uint datacenter)
            {
                await GroupZoneLeaveAll().ConfigureAwait(false);

                return;
            }

            ownLocation.ServerId = datacenter;
        }

        //Zone sync debug log for what's being sent to server
        _logger.LogDebug("Sending ZoneSync join for {world} {territory} {ward} {house} {room}",
            ownLocation.ServerId, ownLocation.TerritoryId, ownLocation.WardId, ownLocation.HouseId, ownLocation.RoomId);

        var defaultPerms = _apiController.DefaultPermissions.DeepClone()!;
        GroupUserPreferredPermissions joinPermissions = GroupUserPreferredPermissions.NoneSet;
        joinPermissions.SetDisableSounds(defaultPerms.DisableGroupSounds);
        joinPermissions.SetDisableAnimations(defaultPerms.DisableGroupAnimations);
        joinPermissions.SetDisableVFX(defaultPerms.DisableGroupVFX);

        try
        {
            await _apiController.GroupZoneJoin(new(ownLocation, joinPermissions)).ConfigureAwait(false);
        }
        catch (HubException ex)
        {
            Logger.LogError(ex, "There was an error sending the ZoneSync message to the hub.");
        }
        catch (AggregateException)
        {
            // TODO Find out who is calling early
            _logger.LogDebug("ZoneSync was called before the server state was connected.");
        }
        catch (InvalidDataException ex)
        {
            _logger.LogWarning(ex, "ZoneSync join failed.");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ZoneSync join failed.");
        }
    }

    /// <summary>
    /// Set the state of the zone based syncshell when the user toggles it on/off from the settings menu
    /// </summary>
    /// <param name="isZoneGroupEnabled"></param>
    /// <returns></returns>
    private async Task GroupZoneJoinEnabled(bool isZoneGroupEnabled)
    {
        if (isZoneGroupEnabled)
        {
            // If the user turns it on, initiate a zone join before actually zoning
            ScheduleGroupZoneSync();
        }
        else
        {
            // Setting changes are immediate, but leaving a group should run off the framework thread
            await CancelPendingZoneSync().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

            // If they turned it off, look up if we have joined a zone sync so we can attempt to leave it
            await GroupZoneLeaveAll().ConfigureAwait(false);
        }
    }

    private async Task GroupZoneLeaveAll()
    {
        if (!_apiController.IsConnected)
        {
            _logger.LogWarning("Can't call GroupZoneLeaveAll when not connected.");

            return;
        }

        var zoneSync = _pairManager.Groups.Where(g => g.Value.PublicData.IsZoneSync).ToArray();
        foreach (var sync in zoneSync)
        {
            Logger.LogDebug("Leaving ZoneSync for zone: {zone}", sync.Value.GID);
            await _apiController.GroupLeave(sync.Value).ConfigureAwait(false);
        }
    }
}