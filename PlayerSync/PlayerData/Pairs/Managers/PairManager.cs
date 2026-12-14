using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Comparer;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.API.Dto.Group;
using MareSynchronos.API.Dto.User;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.PlayerData.Factories;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.Configuration;
using MareSynchronos.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using static MareSynchronos.Services.DalamudUtilService;

namespace MareSynchronos.PlayerData.Pairs;

public sealed class PairManager : DisposableMediatorSubscriberBase
{
    private readonly TimeSpan PausedPairCheckInterval = TimeSpan.FromMinutes(1);

    private readonly MareConfigService _configurationService;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly PairFactory _pairFactory;
    private readonly DalamudUtilService _dalamudUtilService;

    private readonly ConcurrentDictionary<UserData, Pair> _allClientPairs = new(UserDataComparer.Instance);
    private readonly ConcurrentDictionary<GroupData, GroupFullInfoDto> _allGroups = new(GroupDataComparer.Instance);
    private readonly ConcurrentDictionary<string, Pair> _identToUserPairs = new();
    private Lazy<List<Pair>> _directPairsInternal;
    private Lazy<Dictionary<GroupFullInfoDto, List<Pair>>> _groupPairsInternal;
    private Lazy<Dictionary<Pair, List<GroupFullInfoDto>>> _pairsWithGroupsInternal;
    private readonly CancellationTokenSource? _unpausePairCts;

    private Task? _unpausePairTask;
    private readonly ConcurrentDictionary<string, byte> _initializingPairs = new(StringComparer.Ordinal);
    private bool _isConnected = false;
    private bool _isZoning = false;
    private readonly Lock _activeDjLock = new();
    private volatile Pair? _activeDj;

    public PairManager(ILogger<PairManager> logger, PairFactory pairFactory, MareConfigService configurationService, DalamudUtilService dalamudUtilService,
        ServerConfigurationManager serverConfigurationManager, MareMediator mediator)
        : base(logger, mediator)
    {
        _pairFactory = pairFactory;
        _configurationService = configurationService;
        _serverConfigurationManager = serverConfigurationManager;
        _dalamudUtilService = dalamudUtilService;

        _dalamudUtilService.FrameworkCharactersChanged += OnFrameworkCharactersChanged;

        Mediator.Subscribe<ConnectedMessage>(this, (__) =>
        {
            _isConnected = true;
            _ = UpdateVisiblePairs();
        });

        Mediator.Subscribe<ZoneSwitchEndMessage>(this, (__) =>
        {
            _isZoning = false;
            _ = UpdateVisiblePairs();
        });

        Mediator.Subscribe<DisconnectedMessage>(this, (_) =>
        {
            _isConnected = false;
            ClearPairs();
        });

        Mediator.Subscribe<ZoneSwitchStartMessage>(this, (_) => _isZoning = true);
        Mediator.Subscribe<CutsceneEndMessage>(this, (_) => ReapplyPairData());
        Mediator.Subscribe<FilteringSettingChangeMessage>(this, msg => ReapplyPairData(msg.Type, msg.PairUidOrAlias));
        Mediator.Subscribe<UnpauseByReasonMessage>(this, (msg) => _ = UnpauseByReasonAsync(msg.Reason, msg.OtherReason));

        _directPairsInternal = DirectPairsLazy();
        _groupPairsInternal = GroupPairsLazy();
        _pairsWithGroupsInternal = PairsWithGroupsLazy();

        _unpausePairCts?.Dispose();
        _unpausePairCts = new CancellationTokenSource();
        _unpausePairTask = PausedPairExpiredTimerCheckTask(_unpausePairCts.Token);

        Logger.LogTrace("{class} created.", nameof(PairManager));
    }

    public Pair? ActiveDj => CanUpdateSyncDj ? _activeDj : null;

    public bool CanUpdateSyncDj => _configurationService.Current.UseExperimentalAudio && _configurationService.Current.UseExperimentalRedrawHandler;

    public bool IsDj(Pair pair) => (_activeDj == pair || pair.HasRecentDjPlayback) && CanUpdateSyncDj;

    public void ToggleActiveDj(Pair pair)
    {
        lock (_activeDjLock)
        {
            if (!_allClientPairs.TryGetValue(pair.UserData, out var current) || current != pair)
            {
                Logger.LogDebug("[MUSIC] Manual DJ selection ignored for stale pair uid: {uid} name: {name}", pair.UserData.UID, pair.PlayerName);

                return;
            }

            var previousUid = _activeDj?.UserData.UID;
            _activeDj = _activeDj == pair ? null : pair;
            Logger.LogDebug("[MUSIC] Manual DJ selection uid: {uid} name: {name} selected: {selected} previous uid: {previous}", pair.UserData.UID, pair.PlayerName, _activeDj == pair, previousUid);
        }

        RefreshDjPriority();
    }

    public void RefreshDjPriority()
    {
        Mediator.Publish(new RefreshUiMessage());
        Mediator.Publish(new AdaptiveVisibilityChangedMessage());
    }

    public List<Pair> DirectPairs => _directPairsInternal.Value;
    public Dictionary<GroupFullInfoDto, List<Pair>> GroupPairs => _groupPairsInternal.Value;
    public Dictionary<GroupData, GroupFullInfoDto> Groups => _allGroups.ToDictionary(k => k.Key, k => k.Value);
    public Pair? LastAddedUser { get; internal set; }
    public Dictionary<Pair, List<GroupFullInfoDto>> PairsWithGroups => _pairsWithGroupsInternal.Value;
    public bool DeferRecreate { get; set; } = true;

    public void AddGroup(GroupFullInfoDto dto)
    {
        _allGroups[dto.Group] = dto;
        RecreateLazy();
    }

    public void AddGroupPair(GroupPairFullInfoDto dto)
    {
        if (!_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            _allClientPairs[dto.User] = _pairFactory.Create(new UserFullPairDto(dto.User, API.Data.Enum.IndividualPairStatus.None, [dto.GID], dto.SelfToOtherPermissions, dto.OtherToSelfPermissions));
        }
        else
        {
            var data = pair.UserPair;
            if (!data.Groups.Contains(dto.GID, StringComparer.Ordinal))
            {
                data.Groups.Add(dto.GID);
            }

            // A ZoneSync join can change permissions for a pair already connected through another group
            if (pair.IndividualPairStatus != API.Data.Enum.IndividualPairStatus.Bidirectional && _allGroups.TryGetValue(dto.Group, out var group) && group.PublicData.IsZoneSync
                && (data.OwnPermissions != dto.SelfToOtherPermissions || data.OtherPermissions != dto.OtherToSelfPermissions))
            {
                if (pair.IsPaused && !dto.SelfToOtherPermissions.IsPaused())
                {
                    _serverConfigurationManager.RemovePauseReasonForUid(dto.UID);
                    _serverConfigurationManager.RemovePendingPauseForUid(dto.UID);
                }

                data.OwnPermissions = dto.SelfToOtherPermissions;
                data.OtherPermissions = dto.OtherToSelfPermissions;

                // Older servers can send the pause in the join without sending a separate offline event
                if (pair.IsOnline && (pair.IsPaused || data.OtherPermissions.IsPaused()))
                {
                    MarkPairOffline(dto.User);

                    return;
                }

                if (pair.IsOnline)
                {
                    pair.ReapplyCachedData();
                }
            }
        }

        RecreateLazy();
    }

    public Pair? GetPairByUID(string uid)
    {
        var existingPair = _allClientPairs.FirstOrDefault(f => f.Key.UID == uid);
        if (!Equals(existingPair, default(KeyValuePair<UserData, Pair>)))
        {
            return existingPair.Value;
        }

        return null;
    }

    public UserData? GetUserDataByAliasOrUid(string aliasOrUid)
    {
        if (_allClientPairs.TryGetValue(new(aliasOrUid), out var pair))
        {
            return pair.UserData;
        }

        return _allClientPairs.Select(entry => entry.Value.UserData).FirstOrDefault(user => string.Equals(user.Alias, aliasOrUid, StringComparison.Ordinal));
    }

    public Pair? GetPairByAliasOrUID(string aliasOrUid)
    {
        var existingPair = _allClientPairs.FirstOrDefault(f => string.Equals(f.Key.UID, aliasOrUid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(f.Key.Alias, aliasOrUid, StringComparison.OrdinalIgnoreCase));

        if (!Equals(existingPair, default(KeyValuePair<UserData, Pair>)))
        {
            return existingPair.Value;
        }

        return null;
    }

    public Pair? GetPairByPtr(nint ptr)
    {
        if (ptr == nint.Zero)
            return null;

        var existingPair = _allClientPairs.FirstOrDefault(f => f.Value.Address == ptr);
        if (!Equals(existingPair, default(KeyValuePair<UserData, Pair>)))
        {
            return existingPair.Value;
        }

        return null;
    }

    public Pair? GetPairByCID(string cid)
    {
        var existingPair = _allClientPairs.FirstOrDefault(f => f.Value.HashedCID == cid);
        if (!Equals(existingPair, default(KeyValuePair<UserData, Pair>)))
        {
            return existingPair.Value;
        }

        return null;
    }

    public bool TryGetPairByIdent(string ident, out Pair? pair)
    {
        return _identToUserPairs.TryGetValue(ident, out pair);
    }

    public bool TryGetPairByUserData(UserData userData, out Pair? pair)
    {
        return _allClientPairs.TryGetValue(userData, out pair);
    }

    public void AddUserPair(UserFullPairDto dto)
    {
        if (!_allClientPairs.ContainsKey(dto.User))
        {
            _allClientPairs[dto.User] = _pairFactory.Create(dto);
        }
        else
        {
            _allClientPairs[dto.User].UserPair.IndividualPairStatus = dto.IndividualPairStatus;
            _allClientPairs[dto.User].ReapplyCachedData();
        }

        RecreateLazy();
    }

    public void AddUserPair(UserPairDto dto, bool addToLastAddedUser = true)
    {
        if (!_allClientPairs.ContainsKey(dto.User))
        {
            _allClientPairs[dto.User] = _pairFactory.Create(dto);
        }
        else
        {
            addToLastAddedUser = false;
        }

        _allClientPairs[dto.User].UserPair.IndividualPairStatus = dto.IndividualPairStatus;
        _allClientPairs[dto.User].UserPair.OwnPermissions = dto.OwnPermissions;
        _allClientPairs[dto.User].UserPair.OtherPermissions = dto.OtherPermissions;
        if (addToLastAddedUser)
            LastAddedUser = _allClientPairs[dto.User];
        _allClientPairs[dto.User].ReapplyCachedData();
        RecreateLazy();
    }

    public void ClearPairs()
    {
        Logger.LogDebug("Clearing all Pairs");

        DisposePairs(); // this must come first as it references _allClientPairs
        _allClientPairs.Clear();
        _allGroups.Clear();
        _identToUserPairs.Clear();
        _initializingPairs.Clear();
        RecreateLazy();
    }

    public List<Pair> GetOnlineUserPairs() => _allClientPairs.Where(p => !string.IsNullOrEmpty(p.Value.GetPlayerNameHash())).Select(p => p.Value).ToList();

    public int GetVisibleUserCount() => _allClientPairs.Count(p => p.Value.IsVisible);

    public List<UserData> GetVisibleUsers() => [.. _allClientPairs.Where(p => p.Value.IsVisible).Select(p => p.Key)];

    public List<Pair> GetVisiblePairs() => [.. _allClientPairs.Where(p => p.Value.IsVisible).Select(p => p.Value)];

    public void MarkPairOffline(UserData user)
    {
        if (_allClientPairs.TryGetValue(user, out var pair))
        {
            Mediator.Publish(new ClearProfileDataMessage(pair.UserData));
            ResetCachedPlayerInitialization(pair);
            pair.MarkOffline();
        }

        RecreateLazy();
    }

    public void MarkPairOnline(OnlineUserIdentDto dto, bool sendNotif = true)
    {
        if (!_allClientPairs.ContainsKey(dto.User)) throw new InvalidOperationException("No user found for " + dto);

        var pair = _allClientPairs[dto.User];
        if (pair.HasCachedPlayer) // we already have a PairHandler assigned
        {
            RecreateLazy();
            return;
        }

        if (sendNotif && _configurationService.Current.ShowOnlineNotifications
            && (_configurationService.Current.ShowOnlineNotificationsOnlyForIndividualPairs && pair.IsDirectlyPaired && !pair.IsOneSidedPair
            || !_configurationService.Current.ShowOnlineNotificationsOnlyForIndividualPairs)
            && (_configurationService.Current.ShowOnlineNotificationsOnlyForNamedPairs && !string.IsNullOrEmpty(pair.GetNote())
            || !_configurationService.Current.ShowOnlineNotificationsOnlyForNamedPairs))
        {
            string? note = pair.GetNote();
            var msg = !string.IsNullOrEmpty(note) ? $"{note} ({pair.UserData.AliasOrUID}) is now online" : $"{pair.UserData.AliasOrUID} is now online";
            Mediator.Publish(new NotificationMessage("User online", msg, NotificationType.Info, TimeSpan.FromSeconds(5)));
        }

        bool wasAbleToSetPlayerDto = pair.SetOnlinePlayerDto(dto);
        if (!wasAbleToSetPlayerDto)
        {
            Logger.LogWarning("Failed to set OnlinePlayerDto for {pair}", pair.PairUIDName);
            ResetCachedPlayerInitialization(pair);
        }
        else
        {
            pair.IsOnline = true;

            _identToUserPairs[dto.Ident] = pair;
            _ = UpdateVisiblePairs(dto.Ident);
        }

        if (!DeferRecreate)
        {
            RecreateLazy();
        }
    }

    public void RemoveGroup(GroupData data)
    {
        _allGroups.TryRemove(data, out _);

        foreach (var item in _allClientPairs.ToList())
        {
            item.Value.UserPair.Groups.Remove(data.GID);

            if (!item.Value.HasAnyConnection())
            {
                item.Value.MarkOffline();
                ResetCachedPlayerInitialization(item.Value);
                _allClientPairs.TryRemove(item.Key, out _);
            }
        }

        RecreateLazy();
    }

    public void RemoveGroupPair(GroupPairDto dto)
    {
        if (_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            pair.UserPair.Groups.Remove(dto.Group.GID);

            if (!pair.HasAnyConnection())
            {
                ResetCachedPlayerInitialization(pair);
                pair.MarkOffline();
                _allClientPairs.TryRemove(dto.User, out _);
            }
        }

        RecreateLazy();
    }

    public void RemoveUserPair(UserDto dto)
    {
        if (_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            pair.UserPair.IndividualPairStatus = API.Data.Enum.IndividualPairStatus.None;

            if (!pair.HasAnyConnection())
            {
                ResetCachedPlayerInitialization(pair);
                pair.MarkOffline();
                _allClientPairs.TryRemove(dto.User, out _);
            }
        }

        RecreateLazy();
    }

    public void RemoveBlockedPair(UserData user)
    {
        if (_allClientPairs.TryRemove(user, out var pair))
        {
            Mediator.Publish(new ClearProfileDataMessage(user));
            ResetCachedPlayerInitialization(pair);
            pair.MarkOffline();
            RecreateLazy();
        }
    }

    public void SetGroupInfo(GroupInfoDto dto)
    {
        _allGroups[dto.Group].Group = dto.Group;
        _allGroups[dto.Group].Owner = dto.Owner;
        _allGroups[dto.Group].GroupPermissions = dto.GroupPermissions;
        _allGroups[dto.Group].PublicData = dto.PublicData;

        Mediator.Publish(new GroupInfoChanged(dto));

        RecreateLazy();
    }

    public void UpdatePairPermissions(UserPermissionsDto dto)
    {
        if (!_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            _serverConfigurationManager.RemovePauseReasonForUid(dto.User.UID);
            _serverConfigurationManager.RemovePendingPauseForUid(dto.User.UID);
            throw new InvalidOperationException("No such pair for " + dto);
        }

        if (pair.UserPair == null)
        {
            _serverConfigurationManager.RemovePauseReasonForUid(dto.User.UID);
            _serverConfigurationManager.RemovePendingPauseForUid(dto.User.UID);
            throw new InvalidOperationException("No direct pair for " + dto);
        }

        if (pair.UserPair.OtherPermissions.IsPaused() != dto.Permissions.IsPaused())
        {
            Mediator.Publish(new ClearProfileDataMessage(dto.User));
        }

        pair.UserPair.OtherPermissions = dto.Permissions;

        Logger.LogTrace("Paused: {paused}, Anims: {anims}, Sounds: {sounds}, VFX: {vfx}",
            pair.UserPair.OtherPermissions.IsPaused(),
            pair.UserPair.OtherPermissions.IsDisableAnimations(),
            pair.UserPair.OtherPermissions.IsDisableSounds(),
            pair.UserPair.OtherPermissions.IsDisableVFX());

        if (!pair.IsPaused)
        {
            _serverConfigurationManager.RemovePauseReasonForUid(pair.UserData.UID);
            _serverConfigurationManager.RemovePendingPauseForUid(pair.UserData.UID);
            pair.ReapplyCachedData();
        }

        RecreateLazy();
    }

    public void UpdateSelfPairPermissions(UserPermissionsDto dto)
    {
        if (!_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            _serverConfigurationManager.RemovePauseReasonForUid(dto.User.UID);
            _serverConfigurationManager.RemovePendingPauseForUid(dto.User.UID);
            throw new InvalidOperationException("No such pair for " + dto);
        }

        if (pair.UserPair.OwnPermissions.IsPaused() != dto.Permissions.IsPaused())
        {
            Mediator.Publish(new ClearProfileDataMessage(dto.User));
        }

        pair.UserPair.OwnPermissions = dto.Permissions;

        Logger.LogTrace("Paused: {paused}, Anims: {anims}, Sounds: {sounds}, VFX: {vfx}",
            pair.UserPair.OwnPermissions.IsPaused(),
            pair.UserPair.OwnPermissions.IsDisableAnimations(),
            pair.UserPair.OwnPermissions.IsDisableSounds(),
            pair.UserPair.OwnPermissions.IsDisableVFX());

        if (!pair.IsPaused)
        {
            _serverConfigurationManager.RemovePauseReasonForUid(pair.UserData.UID);
            _serverConfigurationManager.RemovePendingPauseForUid(pair.UserData.UID);
            pair.ReapplyCachedData();
        }

        RecreateLazy();
    }

    internal void ReceiveUploadStatus(UserDto dto)
    {
        if (_allClientPairs.TryGetValue(dto.User, out var existingPair) && existingPair.IsVisible)
        {
            existingPair.SetIsUploading();
        }
    }

    internal void SetGroupPairStatusInfo(GroupPairUserInfoDto dto)
    {
        _allGroups[dto.Group].GroupPairUserInfos[dto.UID] = dto.GroupUserInfo;
        RecreateLazy();
    }

    internal void SetGroupPermissions(GroupPermissionDto dto)
    {
        _allGroups[dto.Group].GroupPermissions = dto.Permissions;
        RecreateLazy();
    }

    internal void SetGroupStatusInfo(GroupPairUserInfoDto dto)
    {
        _allGroups[dto.Group].GroupUserInfo = dto.GroupUserInfo;
        RecreateLazy();
    }

    internal void UpdateGroupPairPermissions(GroupPairUserPermissionDto dto)
    {
        _allGroups[dto.Group].GroupUserPermissions = dto.GroupPairPermissions;
        RecreateLazy();
    }

    internal void UpdateIndividualPairStatus(UserIndividualPairStatusDto dto)
    {
        if (_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            pair.UserPair.IndividualPairStatus = dto.IndividualPairStatus;
            RecreateLazy();
        }
    }

    public void ResetCachedPlayerInitialization(Pair pair)
    {
        _identToUserPairs.TryRemove(pair.HashedCID, out _);
    }

    protected override void Dispose(bool disposing)
    {
        _dalamudUtilService.FrameworkCharactersChanged -= OnFrameworkCharactersChanged;

        base.Dispose(disposing);

        _unpausePairCts?.CancelDispose();

        _isConnected = false;
        DisposePairs();
    }

    private void OnFrameworkCharactersChanged(IReadOnlyList<ObjectTablePlayersFrameworkUpdate> changes)
    {
        foreach (var change in changes)
        {
            UpdatePairVisibility(change);
        }
    }

    private Lazy<List<Pair>> DirectPairsLazy() => new(() => _allClientPairs.Select(k => k.Value)
        .Where(k => k.IndividualPairStatus != API.Data.Enum.IndividualPairStatus.None).ToList());

    private void DisposePairs()
    {
        Logger.LogDebug("Disposing all Pairs");
        Parallel.ForEach(_allClientPairs, item =>
        {
            ResetCachedPlayerInitialization(item.Value);
            item.Value.MarkOffline(wait: false);
        });

        RecreateLazy();
    }

    private Lazy<Dictionary<GroupFullInfoDto, List<Pair>>> GroupPairsLazy()
    {
        return new Lazy<Dictionary<GroupFullInfoDto, List<Pair>>>(() =>
        {
            Dictionary<GroupFullInfoDto, List<Pair>> outDict = [];
            foreach (var group in _allGroups)
            {
                outDict[group.Value] = _allClientPairs.Select(p => p.Value).Where(p => p.UserPair.Groups.Exists(g => GroupDataComparer.Instance.Equals(group.Key, new(g)))).ToList();
            }
            return outDict;
        });
    }

    private Lazy<Dictionary<Pair, List<GroupFullInfoDto>>> PairsWithGroupsLazy()
    {
        return new Lazy<Dictionary<Pair, List<GroupFullInfoDto>>>(() =>
        {
            Dictionary<Pair, List<GroupFullInfoDto>> outDict = [];

            foreach (var pair in _allClientPairs.Select(k => k.Value))
            {
                outDict[pair] = _allGroups.Where(k => pair.UserPair.Groups.Contains(k.Key.GID, StringComparer.Ordinal)).Select(k => k.Value).ToList();
            }

            return outDict;
        });
    }

    private void ReapplyPairData(FilteringType type = FilteringType.All, string? pairUidOrAlias = null)
    {
        foreach (var pair in _allClientPairs.Values)
        {
            if (pairUidOrAlias != null && !string.Equals(pair.UserData.UID, pairUidOrAlias, StringComparison.OrdinalIgnoreCase)  && !string.Equals(pair.UserData.Alias, pairUidOrAlias, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (type == FilteringType.Teleports)
            {
                if (pair.ShouldReapplyTeleportFilter)
                {
                    pair.ReapplyCachedData(forced: true);
                }

                continue;
            }

            bool modFilteringChanged = pair.ShouldFilterMods != pair.AppearanceFilterReasons.HasFlag(AppearanceFilterReason.ModFiltering);
            if (type == FilteringType.All || modFilteringChanged)
            {
                pair.ReapplyCachedData(forced: true, doAppearanceChecking: modFilteringChanged);
            }
        }
    }

    private async Task UnpauseByReasonAsync(PauseReason reason, PauseReason? additionalReason)
    {
        var feature = reason switch
        {
            PauseReason.ThresholdHeight => "Auto height pausing",
            _ => "Auto pausing/filtering"
        };
        Mediator.Publish(new NotificationMessage("Auto Unpause", $"{feature} disabled", NotificationType.Info));

        foreach (var pair in _allClientPairs.Values)
        {
            if (!pair.IsPaused)
            {
                continue;
            }

            var userData = pair.UserData;
            var pauseReason = _serverConfigurationManager.GetPauseReasonForUid(userData.UID);
            if (pauseReason != reason && pauseReason != additionalReason)
            {
                continue;
            }

            Logger.LogDebug("Automatically removing paused status for UID: {uid} (reason: {reason})", userData.UID, pauseReason);

            _serverConfigurationManager.RemovePauseReasonForUid(userData.UID);
            _serverConfigurationManager.RemovePendingPauseForUid(userData.UID);

            Mediator.Publish(new UnPauseMessage(userData, false));

            await Task.Delay(250).ConfigureAwait(false);
        }
    }

    private void ClearRemovedActiveDj()
    {
        lock (_activeDjLock)
        {
            if (_activeDj == null || (_allClientPairs.TryGetValue(_activeDj.UserData, out var current) && current == _activeDj))
            {
                return;
            }

            Logger.LogTrace("[MUSIC] Manual DJ cleared after pair removal uid: {uid} name: {name}", _activeDj.UserData.UID, _activeDj.PlayerName);
            _activeDj = null;
        }
    }

    public void RecreateLazy()
    {
        ClearRemovedActiveDj();
        _directPairsInternal = DirectPairsLazy();
        _groupPairsInternal = GroupPairsLazy();
        _pairsWithGroupsInternal = PairsWithGroupsLazy();
        Mediator.Publish(new RefreshUiMessage());
    }

    private void UpdatePairVisibility(ObjectTablePlayersFrameworkUpdate change)
    {
        if (!_identToUserPairs.TryGetValue(change.Ident, out var pair))
        {
            return;
        }

        if (pair.CachedPlayer != null)
        {
            pair.UpdateVisibility(change.IsVisible);
        }

        if (change.IsVisible && !pair.HasCachedPlayer)
        {
            InitializePair(change.Ident, change.Name, change.ContentId, pair);
        }
    }

    private void InitializePair(string ident, string name, ulong contentId, Pair pair)
    {
        if (_isZoning || !_isConnected || pair.HasCachedPlayer || !_initializingPairs.TryAdd(ident, 0))
        {
            return;
        }

        // push this off onto another thread since this originated from a SameThreadMessage
        // especially since this calls RunOnFrameworkThread and we can't await that from an awaited Framework Task
        _ = Task.Run(async () =>
        {
            try
            {
                if (_isZoning || !_isConnected || !_identToUserPairs.ContainsKey(ident) || pair.HasCachedPlayer)
                {
                    return;
                }

                Logger.LogDebug("One-Time Initializing {uid}:{name}", pair.UserData.UID, name);
                await pair.Initialize(name, contentId).ConfigureAwait(false);

                bool visible = await _dalamudUtilService.RunOnFrameworkThread(() =>
                {
                    var currentVisibility = _dalamudUtilService.GetFrameworkCharacterVisibilityByContentId(contentId);

                    return currentVisibility?.Visible == true;
                }).ConfigureAwait(false);

                pair.UpdateVisibility(visible);
                Logger.LogDebug("One-Time Initialized {uid}:{name}", pair.UserData.UID, name);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to initialize {ident}", ident);
            }
            finally
            {
                _initializingPairs.TryRemove(ident, out _);
            }
        });
    }

    private async Task UpdateVisiblePairs(string? ident = null)
    {
        try
        {
            var changes = await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                var idents = ident == null ? _identToUserPairs.Keys.ToArray() : [ident];
                List<ObjectTablePlayersFrameworkUpdate> visible = [];
                foreach (var playerIdent in idents)
                {
                    var visibility = _dalamudUtilService.GetFrameworkCharacterVisibilityByIdent(playerIdent);
                    if (visibility?.Visible == true)
                    {
                        visible.Add(new(visibility.Value.ContentId, playerIdent, visibility.Value.Name, true));
                    }
                }

                return visible;
            }).ConfigureAwait(false);

            foreach (var change in changes)
            {
                UpdatePairVisibility(change);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to update visible pairs");
        }
    }

    private async Task PausedPairExpiredTimerCheckTask(CancellationToken ct)
    {
        try
        {
            Logger.LogDebug("Starting checks for paused players to unpause.");
            var initDelay = TimeSpan.FromMinutes(1);
            await Task.Delay(initDelay, ct).ConfigureAwait(false); // init delay for plugin load

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (_isConnected)
                    {
                        Logger.LogTrace("Checking for paused pairs to unpause...");

                        var onlinePairs = GetOnlineUserPairs();

                        var pendingPausedPairs = _serverConfigurationManager.GetPendingPausedPairUIDs();
                        List<string> pairsToUnPause = new List<string>();

                        foreach (var pausedPair in pendingPausedPairs)
                        {
                            var uid = pausedPair.Key;
                            var pair = GetPairByUID(uid);
                            if (onlinePairs.Any(p => string.Equals(p.UserData.UID, uid, StringComparison.OrdinalIgnoreCase)) || pair == null || !pair.IsPaused)
                            {
                                Logger.LogDebug("Removing stale paused pair entry for UID: {uid}", uid);
                                _serverConfigurationManager.RemovePauseReasonForUid(uid);
                                _serverConfigurationManager.RemovePendingPauseForUid(uid);
                                continue;
                            }

                            if (DateTimeOffset.UtcNow >= pausedPair.Value)
                            {
                                pairsToUnPause.Add(uid);
                            }
                        }

                        foreach (var uidToUnpause in pairsToUnPause)
                        {
                            Logger.LogDebug("Automatically removing paused status for UID: {uid}", uidToUnpause);
                            Mediator.Publish(new UnPauseMessage(new(uidToUnpause), true));
                            await Task.Delay(250).ConfigureAwait(false);
                        }
                    }

                    await Task.Delay(PausedPairCheckInterval, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // normal shutdown
                    break;
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, " paused pair.");

                    await Task.Delay(PausedPairCheckInterval, ct).ConfigureAwait(false);
                }
            }
        }
        catch (TaskCanceledException) { }
        catch (Exception ex)
        {
            Logger.LogCritical(ex, "Error while checking for paused pairs. This background task will now stop.");
        }
        finally
        {
            _unpausePairTask = null;
        }
    }
}