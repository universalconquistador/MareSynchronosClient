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
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using static MareSynchronos.Services.DalamudUtilService;

namespace MareSynchronos.PlayerData.Pairs;

public sealed class PairManager : DisposableMediatorSubscriberBase, IAsyncDisposable
{
    private readonly TimeSpan PausedPairCheckInterval = TimeSpan.FromMinutes(1);

    private readonly MareConfigService _configurationService;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly PairFactory _pairFactory;
    private readonly CancellationToken _applicationStopping;
    private readonly TaskCompletionSource _pairWorkFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _pendingPairWork = 1;
    private readonly DalamudUtilService _dalamudUtilService;

    private readonly ConcurrentDictionary<UserData, Pair> _allClientPairs = new(UserDataComparer.Instance);
    private readonly ConcurrentDictionary<GroupData, GroupFullInfoDto> _allGroups = new(GroupDataComparer.Instance);
    private readonly ConcurrentDictionary<string, Pair> _identToUserPairs = new();
    private readonly Dictionary<UserData, (OnlineUserIdentDto Dto, bool SendNotification)> _pendingOnline = new(UserDataComparer.Instance);
    private readonly SemaphoreSlim _pairUpdateSemaphore = new(1, 1);
    private Queue<Action>? _pendingPairUpdates; // this is to better the incorrect online/offline state players have complained about
    private int _pairLoadVersion;
    private bool _onlinePairsRequested;
    private Lazy<List<Pair>> _directPairsInternal;
    private Lazy<Dictionary<GroupFullInfoDto, List<Pair>>> _groupPairsInternal;
    private Lazy<Dictionary<Pair, List<GroupFullInfoDto>>> _pairsWithGroupsInternal;
    private readonly CancellationTokenSource _unpausePairCts;
    private readonly Task _unpausePairTask;
    private readonly ConcurrentDictionary<string, byte> _initializingPairs = new(StringComparer.Ordinal);
    private bool _isConnected = false;
    private volatile bool _filterDirectPairsTemporarily;
    private bool _isZoning = false;

    public PairManager(ILogger<PairManager> logger, PairFactory pairFactory, MareConfigService configurationService, DalamudUtilService dalamudUtilService,
        ServerConfigurationManager serverConfigurationManager, MareMediator mediator, IHostApplicationLifetime lifetime)
        : base(logger, mediator)
    {
        _pairFactory = pairFactory;
        _applicationStopping = lifetime.ApplicationStopping;
        _applicationStopping.Register(CompletePairWork);
        _configurationService = configurationService;
        _serverConfigurationManager = serverConfigurationManager;
        _dalamudUtilService = dalamudUtilService;

        _dalamudUtilService.FrameworkCharactersChanged += OnFrameworkCharactersChanged;

        Mediator.Subscribe<ConnectedMessage>(this, (__) =>
        {
            if (_isConnected || _applicationStopping.IsCancellationRequested)
            {
                return;
            }

            _isConnected = true;
            _ = UpdateVisiblePairs();
        });

        Mediator.Subscribe<ZoneSwitchEndMessage>(this, (__) =>
        {
            _isZoning = false;
            _ = UpdateVisiblePairs();
        });

        Mediator.Subscribe<DisconnectedMessage>(this, (__) =>
        {
            _isConnected = false;
            if (!_applicationStopping.IsCancellationRequested)
            {
                _ = RunPairUpdateAsync(ClearPairs, defer: false);
            }
        });

        Mediator.Subscribe<ZoneSwitchStartMessage>(this, (_) => _isZoning = true);
        Mediator.Subscribe<CutsceneEndMessage>(this, _ => ReapplyPairData(FilteringType.Resources));
        Mediator.Subscribe<FilteringSettingChangeMessage>(this, msg => ReapplyPairData(msg.Type));
        Mediator.Subscribe<UnpauseByReasonMessage>(this, (msg) => _ = UnpauseByReasonAsync(msg.Reason, msg.OtherReason));

        _directPairsInternal = DirectPairsLazy();
        _groupPairsInternal = GroupPairsLazy();
        _pairsWithGroupsInternal = PairsWithGroupsLazy();

        _unpausePairCts = CancellationTokenSource.CreateLinkedTokenSource(_applicationStopping);
        _unpausePairTask = PausedPairExpiredTimerCheckTask(_unpausePairCts.Token);

        Logger.LogTrace("{class} created.", nameof(PairManager));
    }

    public List<Pair> DirectPairs => _directPairsInternal.Value;
    public Dictionary<GroupFullInfoDto, List<Pair>> GroupPairs => _groupPairsInternal.Value;
    public Dictionary<GroupData, GroupFullInfoDto> Groups => _allGroups.ToDictionary(k => k.Key, k => k.Value);
    public Pair? LastAddedUser { get; internal set; }
    public Dictionary<Pair, List<GroupFullInfoDto>> PairsWithGroups => _pairsWithGroupsInternal.Value;

    // count work before checking the stop token so shutdown cannot miss a worker that is starting
    public async Task RunPairWorkAsync(Func<Task> work)
    {
        Interlocked.Increment(ref _pendingPairWork);
        try
        {
            if (!_applicationStopping.IsCancellationRequested)
            {
                await work().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex) when (_applicationStopping.IsCancellationRequested || ex.CancellationToken.IsCancellationRequested)
        {
            // 
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Pair background work failed");
        }
        finally
        {
            CompletePairWork();
        }
    }

    private void CompletePairWork()
    {
        if (Interlocked.Decrement(ref _pendingPairWork) == 0)
        {
            _pairWorkFinished.TrySetResult();
        }
    }

    public Task PendingPairWork => _pairWorkFinished.Task;

    // this must be kept async because we wind up hitting the framework thread
    public async Task RunPairUpdateAsync(Action update, bool defer = true, bool isOnlineStatusUpdate = false)
    {
        await _pairUpdateSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            // the final clear is the only pair update allowed after shutdown begins
            if (_applicationStopping.IsCancellationRequested && update != ClearPairs)
            {
                return;
            }                

            if (defer && _pendingPairUpdates != null)
            {
                // only queue online status changes once we request the online pair list
                if (!isOnlineStatusUpdate || _onlinePairsRequested)
                {
                    _pendingPairUpdates.Enqueue(update);
                }
            }
            else
            {
                update();
            }
        }
        finally
        {
            _pairUpdateSemaphore.Release();
        }
    }

    public async Task<int> BeginPairLoadAsync()
    {
        int version = 0;
        await RunPairUpdateAsync(() =>
        {
            version = ++_pairLoadVersion;
            _pendingPairUpdates = new();
            _onlinePairsRequested = false;
            _pendingOnline.Clear();
        }, defer: false).ConfigureAwait(false);

        return version;
    }

    public async Task<bool> BeginOnlinePairLoadAsync(int version)
    {
        bool started = false;
        await RunPairUpdateAsync(() =>
        {
            if (version == _pairLoadVersion && _pendingPairUpdates != null)
            {
                _onlinePairsRequested = true;
                started = true;
            }
        }, defer: false).ConfigureAwait(false);

        return started;
    }

    public Task CancelPairLoadAsync(int? version = null)
    {
        return RunPairUpdateAsync(() =>
        {
            if (version == null || version == _pairLoadVersion)
            {
                _pendingPairUpdates = null;
            }
        }, defer: false);
    }

    public async Task<bool> CompletePairLoadAsync(int version, List<GroupFullInfoDto> groups, List<UserFullPairDto> pairs, List<OnlineUserIdentDto> online)
    {
        bool applied = false;
        await RunPairUpdateAsync(() =>
        {
            if (_pairLoadVersion != version || _pendingPairUpdates == null)
            {
                return;
            }

            try
            {
                UpdatePairsFromServerList(groups, pairs, online);

                // sequencing matters here when dtos may arrive from the server mid process
                while (_pendingPairUpdates.TryDequeue(out var update))
                {
                    update();
                }

                applied = true;
            }
            finally
            {
                _pendingPairUpdates = null;
                RecreateLazy(); // ensure this isn't being called everywhere
            }
        }, defer: false).ConfigureAwait(false);

        if (applied && _isConnected)
        {
            _ = UpdateVisiblePairs();
        }

        return applied;
    }

    private void UpdatePairsFromServerList(List<GroupFullInfoDto> groups, List<UserFullPairDto> pairs, List<OnlineUserIdentDto> online)
    {
        var groupIds = groups.Select(g => g.Group).ToHashSet(GroupDataComparer.Instance);
        foreach (var group in _allGroups)
        {
            if (!groupIds.Contains(group.Key))
            {
                _allGroups.TryRemove(group.Key, out _);
            }
        }
        foreach (var group in groups)
        {
            _allGroups[group.Group] = group;
        }

        var users = pairs.Select(p => p.User).ToHashSet(UserDataComparer.Instance);
        var onlineUsers = online.Select(p => p.User).ToHashSet(UserDataComparer.Instance);
        foreach (var (user, pair) in _allClientPairs)
        {
            if (!users.Contains(user))
            {
                RemovePair(user);
            }
            else if (pair.IsOnline && !onlineUsers.Contains(user))
            {
                MarkPairOffline(user);
            }
        }

        foreach (var dto in pairs)
        {
            AddUserPair(dto);
        }
        foreach (var dto in online)
        {
            MarkPairOnline(dto, sendNotif: false);
        }
    }

    internal event Action<string>? PairIsNowVisible;

    public void AddGroup(GroupFullInfoDto dto)
    {
        _allGroups[dto.Group] = dto;
        RecreateLazy();
    }

    public void AddGroupPair(GroupPairFullInfoDto dto)
    {
        if (!_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            pair = _pairFactory.Create(new UserFullPairDto(dto.User, API.Data.Enum.IndividualPairStatus.None, [dto.GID], dto.SelfToOtherPermissions, dto.OtherToSelfPermissions));
            _allClientPairs[dto.User] = pair;
        }
        else
        {
            var data = pair.UserPair;
            bool zoneOnly = pair.IsZoneSyncOnlyPair;
            var joined = !data.Groups.Contains(dto.GID, StringComparer.Ordinal);
            var permissionsChanged = data.OwnPermissions != dto.SelfToOtherPermissions || data.OtherPermissions != dto.OtherToSelfPermissions;
            if (joined || permissionsChanged)
            {
                var groups = data.Groups;

                if (joined)
                {
                    groups = data.Groups.ToList();
                    groups.Add(dto.GID);
                }

                pair.UserPair = new UserFullPairDto(
                    data.User,
                    data.IndividualPairStatus,
                    groups,
                    dto.SelfToOtherPermissions,
                    dto.OtherToSelfPermissions);
            }

            if (permissionsChanged)
            {
                if (data.OwnPermissions.IsPaused() && !dto.SelfToOtherPermissions.IsPaused())
                {
                    _serverConfigurationManager.RemovePauseReasonForUid(dto.UID);
                    _serverConfigurationManager.RemovePendingPauseForUid(dto.UID);
                }

                // Older servers can send the pause in the join without sending a separate offline event
                if (pair.IsOnline && (pair.IsPaused || dto.OtherToSelfPermissions.IsPaused()))
                {
                    MarkPairOffline(dto.User);

                    return;
                }
            }

            if (permissionsChanged || zoneOnly != pair.IsZoneSyncOnlyPair)
            {
                UpdateTemporaryAppearanceFilter(pair);
                pair.ReapplyCachedData();
            }
        }

        FinishAddingPair(pair);
    }

    public Pair? GetPairByUID(string uid)
    {
        return _allClientPairs.TryGetValue(new(uid), out var pair) ? pair : null;
    }

    public Pair? GetPairByAliasOrUID(string aliasOrUid)
    {
        if (_allClientPairs.TryGetValue(new(aliasOrUid), out var pair))
        {
            return pair;
        }

        foreach (var entry in _allClientPairs)
        {
            var user = entry.Value.UserData;
            if (string.Equals(user.UID, aliasOrUid, StringComparison.OrdinalIgnoreCase) || string.Equals(user.Alias, aliasOrUid, StringComparison.OrdinalIgnoreCase))
            {
                return entry.Value;
            }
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

    public bool TryGetPairByIdent(string ident, out Pair? pair)
    {
        return _identToUserPairs.TryGetValue(ident, out pair);
    }

    public bool TryGetPairByUserData(UserData userData, out Pair? pair)
    {
        return _allClientPairs.TryGetValue(userData, out pair);
    }

    private void AddUserPair(UserFullPairDto dto)
    {
        if (!_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            _allClientPairs[dto.User] = _pairFactory.Create(dto);

            return;
        }

        bool zoneOnly = pair.IsZoneSyncOnlyPair;
        var previous = pair.UserPair;
        pair.UserPair = dto;
        UpdateTemporaryAppearanceFilter(pair);
        if (previous.OwnPermissions != dto.OwnPermissions || previous.OtherPermissions != dto.OtherPermissions
            || previous.IndividualPairStatus != dto.IndividualPairStatus || zoneOnly != pair.IsZoneSyncOnlyPair)
        {
            pair.ReapplyCachedData();
        }
    }

    public void AddUserPair(UserPairDto dto)
    {
        if (!_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            pair = _pairFactory.Create(dto);
            _allClientPairs[dto.User] = pair;
            LastAddedUser = pair;
        }
        else
        {
            pair.UserPair.IndividualPairStatus = dto.IndividualPairStatus;
            pair.UserPair.OwnPermissions = dto.OwnPermissions;
            pair.UserPair.OtherPermissions = dto.OtherPermissions;
            UpdateTemporaryAppearanceFilter(pair);
            pair.ReapplyCachedData();
        }

        FinishAddingPair(pair);
    }

    private void ClearPairs()
    {
        Logger.LogDebug("Clearing all Pairs");
        _pendingPairUpdates = null;
        _pendingOnline.Clear();

        if (_applicationStopping.IsCancellationRequested || _dalamudUtilService.IsOnFrameworkThread)
        {
            foreach (var pair in _allClientPairs.Values)
            {
                SetOffline(pair, wait: false);
            }
        }
        else
        {
            Parallel.ForEach(_allClientPairs, item => SetOffline(item.Value, wait: false));
        }

        _allClientPairs.Clear();
        _allGroups.Clear();
        _identToUserPairs.Clear();
        _initializingPairs.Clear();
        RecreateLazy();
    }

    internal void GetVisibleDirectPairs(HashSet<ulong> contentIds)
    {
        contentIds.Clear();
        if (!_isConnected)
        {
            return;
        }

        foreach (var (contentId, ident) in _dalamudUtilService.GetVisiblePlayerIdents())
        {
            if (_identToUserPairs.TryGetValue(ident, out var pair) && pair.IsBidirectionalPair)
            {
                contentIds.Add(contentId);
            }
        }
    }

    internal bool SetTemporaryAppearanceFilters(ReadOnlySpan<ulong> contentIds, bool includeDirectPairs, string? reason = null)
    {
        if (!_isConnected || _applicationStopping.IsCancellationRequested)
        {
            return false;
        }

        _filterDirectPairsTemporarily = includeDirectPairs;
        reason = reason?.Trim() ?? string.Empty;
        foreach (var (contentId, ident) in _dalamudUtilService.GetVisiblePlayerIdents())
        {
            if (_identToUserPairs.TryGetValue(ident, out var pair))
            {
                UpdateTemporaryAppearanceFilter(pair, contentIds.Contains(contentId), reason);
            }
        }

        return true;
    }

    private void UpdateTemporaryAppearanceFilter(Pair pair, bool? requested = null, string? reason = null)
    {
        bool filtered = (requested ?? pair.IsTemporarilyFiltered) && (_filterDirectPairsTemporarily || !pair.IsBidirectionalPair);
        var filter = filtered ? reason ?? pair.TemporaryAppearanceFilterReason : null;
        if (!requested.HasValue || !string.Equals(filter, pair.TemporaryAppearanceFilterReason, StringComparison.Ordinal))
        {
            pair.SetTemporaryAppearanceFilter(filter);
        }
    }

    public IEnumerable<Pair> EnumerateOnlinePairs() => _identToUserPairs.Select(entry => entry.Value);

    public IEnumerable<Pair> EnumerateVisiblePairs() => EnumerateOnlinePairs().Where(pair => pair.IsVisible);

    public IEnumerable<UserData> EnumerateVisibleUsers() => EnumerateVisiblePairs().Select(pair => pair.UserData);

    private void FinishAddingPair(Pair pair)
    {
        if (_pendingOnline.Remove(pair.UserData, out var pending) && !pair.IsPaused && !pair.UserPair.OtherPermissions.IsPaused())
        {
            MarkPairOnline(pending.Dto, pending.SendNotification);
        }
        else
        {
            RecreateLazy();
        }
    }

    private void SetOffline(Pair pair, bool wait = true)
    {
        _identToUserPairs.TryRemove(new(pair.HashedCID, pair));
        pair.MarkOffline(wait);
    }

    public void MarkPairOffline(UserData user)
    {
        _pendingOnline.Remove(user);
        if (_allClientPairs.TryGetValue(user, out var pair))
        {
            SetOffline(pair);
            Mediator.Publish(new ClearProfileDataMessage(pair.UserData));
            RecreateLazy();
        }
    }

    public void MarkPairOnline(OnlineUserIdentDto dto, bool sendNotif = true)
    {
        if (!_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            // online status can arrive before the direct or group membership
            _pendingOnline[dto.User] = (dto, sendNotif);

            return;
        }

        if (pair.IsOnline)
        {
            if (string.Equals(pair.HashedCID, dto.Ident, StringComparison.Ordinal))
            {
                _identToUserPairs.TryAdd(dto.Ident, pair);

                return;
            }

            SetOffline(pair);
        }

        pair.MarkOnline(dto.Ident);
        _identToUserPairs[dto.Ident] = pair;
        if (_pendingPairUpdates == null)
        {
            _ = UpdateVisiblePairs(dto.Ident);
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

        RecreateLazy();
    }

    private void RemoveGroupFromPair(Pair pair, string groupId)
    {
        var data = pair.UserPair;
        var index = data.Groups.IndexOf(groupId);
        if (index < 0)
        {
            return;
        }

        bool zoneOnly = pair.IsZoneSyncOnlyPair;
        var groups = data.Groups.ToList();
        groups.RemoveAt(index);
        pair.UserPair = new UserFullPairDto(
            data.User,
            data.IndividualPairStatus,
            groups,
            data.OwnPermissions,
            data.OtherPermissions);
        UpdateTemporaryAppearanceFilter(pair);
        if (pair.IsPaired && zoneOnly != pair.IsZoneSyncOnlyPair)
        {
            pair.ReapplyCachedData();
        }
    }

    public void RemoveGroup(GroupData data)
    {
        _allGroups.TryRemove(data, out _);

        foreach (var item in _allClientPairs.ToList())
        {
            RemoveGroupFromPair(item.Value, data.GID);

            if (!item.Value.HasAnyConnection())
            {
                RemovePair(item.Key, refresh: false);
            }
        }

        RecreateLazy();
    }

    public void RemovePairConnection(UserData user, string? groupId = null)
    {
        if (!_allClientPairs.TryGetValue(user, out var pair))
        {
            _pendingOnline.Remove(user);

            return;
        }

        if (groupId == null)
        {
            pair.UserPair.IndividualPairStatus = API.Data.Enum.IndividualPairStatus.None;
            if (pair.IsPaired)
            {
                UpdateTemporaryAppearanceFilter(pair);
                pair.ReapplyCachedData();
            }
        }
        else
        {
            RemoveGroupFromPair(pair, groupId);
        }

        if (!pair.HasAnyConnection())
        {
            RemovePair(user);
        }
        else
        {
            RecreateLazy();
        }
    }

    public void RemovePair(UserData user, bool refresh = true)
    {
        _pendingOnline.Remove(user);
        if (_allClientPairs.TryRemove(user, out var pair))
        {
            SetOffline(pair);
            Mediator.Publish(new ClearProfileDataMessage(user));
            if (refresh)
            {
                RecreateLazy();
            }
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
        UpdateTemporaryAppearanceFilter(pair);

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
        UpdateTemporaryAppearanceFilter(pair);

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
            bool direct = pair.IsBidirectionalPair;
            pair.UserPair.IndividualPairStatus = dto.IndividualPairStatus;
            UpdateTemporaryAppearanceFilter(pair);
            if (direct != pair.IsBidirectionalPair)
            {
                pair.ReapplyCachedData();
            }

            RecreateLazy();
        }
    }

    protected override void Dispose(bool disposing)
    {
        _dalamudUtilService.FrameworkCharactersChanged -= OnFrameworkCharactersChanged;

        base.Dispose(disposing);

        _unpausePairCts.Cancel();
        _unpausePairCts.Dispose();
        _isConnected = false;
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await _unpausePairTask.ConfigureAwait(false);
        await RunPairUpdateAsync(ClearPairs, defer: false).ConfigureAwait(false);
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

    private void ReapplyPairData(FilteringType type)
    {
        foreach (var pair in EnumerateOnlinePairs())
        {
            if (!pair.HasCachedData || pair.IsPaused || pair.UserPair.OtherPermissions.IsPaused())
            {
                continue;
            }

            bool affected = type switch
            {
                FilteringType.Teleports => pair.ShouldReapplyTeleportFilter,
                FilteringType.ZoneSync => pair.IsZoneSyncOnlyPair,
                FilteringType.Performance => pair.HasDataApplicationTaskRunning || !pair.AppearanceFilterReasons.HasFlag(CharacterDataFilterReason.ModFiltering),
                FilteringType.ModFiltering => pair.ShouldReapplyModFilter,
                _ => true
            };

            if (affected)
            {
                pair.ReapplyCachedData(forced: type == FilteringType.Resources);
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

            await Task.Delay(250, _applicationStopping).ConfigureAwait(false);
        }
    }

    private void RecreateLazy()
    {
        if (_pendingPairUpdates != null)
        {
            return;
        }

        _directPairsInternal = DirectPairsLazy();
        _groupPairsInternal = GroupPairsLazy();
        _pairsWithGroupsInternal = PairsWithGroupsLazy();
        Mediator.Publish(new RefreshUiMessage());
    }

    private void UpdatePairVisibility(ObjectTablePlayersFrameworkUpdate change)
    {
        if (_applicationStopping.IsCancellationRequested || !_identToUserPairs.TryGetValue(change.Ident, out var pair))
        {
            return;
        }

        if (!change.IsVisible || pair.CachedPlayer != null)
        {
            UpdatePairVisibility(pair, change.IsVisible);
        }

        if (change.IsVisible && !pair.HasCachedPlayer)
        {
            InitializePair(change.Ident, change.Name, change.HomeWorldId, change.ContentId, pair);
        }
    }

    private void UpdatePairVisibility(Pair pair, bool visible)
    {
        var wasVisible = pair.IsVisible;
        pair.UpdateVisibility(visible);
        if (!wasVisible && pair.IsVisible)
        {
            PairIsNowVisible?.Invoke(pair.UserData.UID);
        }
    }

    private void InitializePair(string ident, string name, uint homeWorldId, ulong contentId, Pair pair)
    {
        if (_applicationStopping.IsCancellationRequested || _isZoning || !_isConnected || pair.HasCachedPlayer || !_initializingPairs.TryAdd(ident, 0))
        {
            return;
        }

        // push this off onto another thread since this originated from a SameThreadMessage
        // especially since this calls RunOnFrameworkThread and we can't await that from an awaited Framework Task
        _ = RunPairWorkAsync(() => Task.Run(async () =>
        {
            try
            {
                if (_applicationStopping.IsCancellationRequested || _isZoning || !_isConnected || !_identToUserPairs.TryGetValue(ident, out var current) || current != pair || pair.HasCachedPlayer)
                {
                    return;
                }

                Logger.LogDebug("One-Time Initializing {uid}:{name}", pair.UserData.UID, name);
                await pair.Initialize(ident, name, homeWorldId, contentId, _applicationStopping).ConfigureAwait(false);

                bool visible = await _dalamudUtilService.RunOnFrameworkThread(() =>
                {
                    var currentVisibility = _dalamudUtilService.GetFrameworkCharacterVisibilityByContentId(contentId);

                    return currentVisibility?.Visible == true;
                }, cancellationToken: _applicationStopping).ConfigureAwait(false);

                if (_applicationStopping.IsCancellationRequested || !_identToUserPairs.TryGetValue(ident, out var active) || active != pair)
                {
                    return;
                }

                UpdatePairVisibility(pair, visible);
                Logger.LogDebug("One-Time Initialized {uid}:{name}", pair.UserData.UID, name);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.LogWarning(ex, "Failed to initialize {ident}", ident);
            }
            finally
            {
                _initializingPairs.TryRemove(ident, out _);
            }
        }));
    }

    private Task UpdateVisiblePairs(string? ident = null)
    {
        return RunPairWorkAsync(async () =>
        {
            var changes = await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                IEnumerable<string> idents = ident == null ? _identToUserPairs.Keys : [ident];
                List<ObjectTablePlayersFrameworkUpdate> visible = [];
                foreach (var playerIdent in idents)
                {
                    var visibility = _dalamudUtilService.GetFrameworkCharacterVisibilityByIdent(playerIdent);
                    if (visibility?.Visible == true)
                    {
                        visible.Add(new(visibility.Value.ContentId, playerIdent, visibility.Value.Name, visibility.Value.HomeWorldId, true));
                    }
                }

                return visible;
            }, cancellationToken: _applicationStopping).ConfigureAwait(false);

            foreach (var change in changes)
            {
                UpdatePairVisibility(change);
            }
        });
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

                        var pendingPausedPairs = _serverConfigurationManager.GetPendingPausedPairUIDs();
                        List<string> pairsToUnPause = new List<string>();

                        foreach (var pausedPair in pendingPausedPairs)
                        {
                            var uid = pausedPair.Key;
                            var pair = GetPairByUID(uid);
                            if (pair == null || pair.IsOnline || !pair.IsPaused)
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
                            await Task.Delay(250, ct).ConfigureAwait(false);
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
    }
}