using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.API.Dto.User;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.PlayerData.Factories;
using MareSynchronos.Services.Events;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.Configuration;
using Microsoft.Extensions.Logging;
using PlayerSync.Api;
using System.Collections.Concurrent;

namespace MareSynchronos.PlayerData.Pairs;

public class Pair
{
    private readonly ILogger<Pair> _logger;
    private readonly PairHandlerFactory _cachedPlayerFactory;
    private readonly PairDataApplicationHandlerFactory _pairDataApplicationHandlerFactory;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly MareConfigService _configService;
    private readonly MareMediator _mediator;

    private readonly SemaphoreSlim _creationSemaphore = new(1);

    private volatile UserFullPairDto _userPair;
    private volatile string? _ident;
    private volatile bool _manualFilter;
    private int _filterVersion;
    private bool? _hasProfile = null;

    public Pair(ILogger<Pair> logger, UserFullPairDto userPair, PairHandlerFactory cachedPlayerFactory, PairDataApplicationHandlerFactory pairDataApplicationHandlerFactory,
        MareMediator mediator, ServerConfigurationManager serverConfigurationManager, MareConfigService mareConfigService)
    {
        _logger = logger;
        _userPair = userPair;
        _cachedPlayerFactory = cachedPlayerFactory;
        _pairDataApplicationHandlerFactory = pairDataApplicationHandlerFactory;
        _serverConfigurationManager = serverConfigurationManager;
        _configService = mareConfigService;
        _mediator = mediator;
    }

    public bool HasCachedPlayer => CachedPlayer != null && !string.IsNullOrEmpty(CachedPlayer.PlayerName) && IsOnline;
    public bool HasDataHandler => DataHandler != null;
    public CharacterData? ReceivedData => DataHandler?.ReceivedData;
    public bool HasCachedData => DataHandler?.HasCachedData ?? false;
    public IndividualPairStatus IndividualPairStatus => UserPair.IndividualPairStatus;
    public bool IsDirectlyPaired => IndividualPairStatus != IndividualPairStatus.None;
    public bool IsBidirectionalPair => IndividualPairStatus == IndividualPairStatus.Bidirectional;
    public bool IsOneSidedPair => IndividualPairStatus == IndividualPairStatus.OneSided;
    public bool IsOnline => _ident != null;
    public bool IsModelReady => CachedPlayer?.IsModelReady ?? false;
    public bool IsPaired
    {
        get
        {
            var pair = UserPair;
            return pair.IndividualPairStatus == IndividualPairStatus.Bidirectional || pair.Groups.Any();
        }
    }

    public bool IsZoneSyncOnlyPair
    {
        get
        {
            var pair = UserPair;
            return pair.IndividualPairStatus != IndividualPairStatus.Bidirectional && pair.Groups.All(g => g.StartsWith(Constants.GroupZoneSyncPrefix));
        }
    }

    public bool IsPaused => UserPair.OwnPermissions.IsPaused();
    public bool HasLoadingPriority { get; private set; }
    public string ExcludedExtension { get; private set; } = string.Empty;
    public int FilterVersion => Volatile.Read(ref _filterVersion);
    public bool HasFilteredFiles => DataHandler?.HasFilteredFiles == true;
    public bool IsAppearanceFiltered => AppearanceFilterReasons != CharacterDataFilterReason.None;
    public CharacterDataFilterReason AppearanceFilterReasons => DataHandler?.AppearanceFilterReasons ?? CharacterDataFilterReason.None;
    private bool CanApplyAppearance => IsOnline && IsPaired && !IsPaused && !UserPair.OtherPermissions.IsPaused();
    public bool CanChangeAppearance => IsVisible && CanApplyAppearance;
    public bool IsManuallyFiltered => _manualFilter;
    public bool CanFilterAppearance => HasAppliedUnfilteredAppearance && !IsAppearanceFiltered && !IsManuallyFiltered && CanChangeAppearance;
    public bool CanForceLoadAppearance => IsAppearanceFiltered && CanChangeAppearance;
    public bool HasAppliedUnfilteredAppearance => DataHandler?.HasAppliedUnfilteredAppearance ?? false;
    public PairFilterType IpcFilter
    {
        get
        {
            var notes = _serverConfigurationManager.CurrentNotesStorage();
            var type = notes.IpcPairFilters.GetValueOrDefault(UserData.UID);

            return type switch
            {
                PairFilterType.ModFiltering when PerformanceConfigurationManager.HasOverride(notes.UIDsToOverrideFilter, UserData) => PairFilterType.None,
                PairFilterType.Adaptive when PerformanceConfigurationManager.HasOverride(notes.UIDsToOverrideVisibility, UserData) => PairFilterType.None,
                _ => type
            };
        }
    }

    public bool ShouldFilterMods(PairFilterType ipcFilter) => ipcFilter == PairFilterType.ModFiltering || (_configService.Current.FilterMods && !BypassesModFiltering);
    public bool ShouldReapplyModFilter => HasDataApplicationTaskRunning || ShouldFilterMods(IpcFilter) != AppearanceFilterReasons.HasFlag(CharacterDataFilterReason.ModFiltering);
    public bool ShouldReapplyTeleportFilter => DataHandler?.HasFilterableTeleports == true && !BypassesModFiltering;
    public bool BypassesModFiltering
    {
        get
        {
            var config = _configService.Current;
            return (!config.DoFilteringBidirectionDirectPairs && IndividualPairStatus == IndividualPairStatus.Bidirectional) || PerformanceConfigurationManager.HasOverride(_serverConfigurationManager.CurrentNotesStorage().UIDsToOverrideFilter, UserData);
        }
    }
    public bool IsVisible => CachedPlayer?.IsVisible ?? false;
    public bool CanApplyModdedData => HasCachedPlayer && IsVisible && IsModelReady && DataHandler is { IsZoneSyncLoadDelayed: false } && !HasDataApplicationTaskRunning
        && DateTimeOffset.UtcNow - LastDataApplicationTime > TimeSpan.FromMilliseconds(250);
    public string? PlayerName => CachedPlayer?.PlayerName ?? string.Empty;
    public string? PlayerNameWorld => CachedPlayer?.PlayerNameWorld ?? string.Empty;
    public string PairUIDName => $"{UserData.UID}:{(string.IsNullOrWhiteSpace(PlayerName) ? "NULLPLAYER" : PlayerName)}";
    public ConcurrentDictionary<string, string> ActiveCompressionRedirects => DataHandler?.ActiveCompressionRedirects ?? [];
    public bool HasDataApplicationTaskRunning => DataHandler?.HasDataApplicationTaskRunning ?? false;
    public long LastAppliedDataBytes => DataHandler?.LastAppliedDataBytes ?? -1;
    public DateTimeOffset LastDataApplicationTime => DataHandler?.LastDataApplicationTime ?? DateTimeOffset.MinValue;
    public IReadOnlyDictionary<ObjectKind, ConcurrentDictionary<PlayerChanges, double>>? DataApplicationTiming => DataHandler?.DataApplicationTiming;
    public ConcurrentDictionary<string, string> MissingFiles => DataHandler?.MissingFiles ?? [];
    public long LastAppliedDataTris { get; set; } = -1;
    public long LastAppliedApproximateVRAMBytes { get; set; } = -1;
    public int LastAppliedCompressedAlternates { get; set; } = -1;
    public DateTimeOffset? LastLoadedSoundSinceRedrawTime { get; set; } = null;
    public string LastLoadedSoundSinceRedraw { get; set; } = string.Empty;
    public string HashedCID => _ident ?? string.Empty;
    public ulong ContendId => CachedPlayer?.ContentId ?? 0;
    public nint Address => CachedPlayer?.PlayerCharacter ?? nint.Zero;
    public UserData UserData => UserPair.User;
    public ulong PlayerCharacterId => CachedPlayer?.PlayerCharacterId ?? ulong.MaxValue;
    public UserFullPairDto UserPair { get => _userPair; set => _userPair = value; }
    public PairHandler? CachedPlayer { get; private set; }
    private PairDataApplicationHandler? DataHandler { get; set; }
    public DateTimeOffset? LastLoadedVFXSinceRedrawTime { get; set; } = null;
    public string LastLoadedVFXSinceRedraw { get; set; } = string.Empty;

    public bool HasProfile
    {
        get
        {
            if (_hasProfile == null)
                return UserPair.User.HasProfile ?? false;

            return _hasProfile.Value;
        }
        set
        {
            _hasProfile = value;
        }
    }

    public override string ToString()
    {
        return UserData.AliasOrUID + ":" + PlayerName + ":" + (IsVisible ? "HasChar" : "NoChar");
    }

    public bool PairStateVisibility(StatePairVisibility visibility)
    {
        return visibility switch
        {
            StatePairVisibility.DirectPairsOnly => IndividualPairStatus == IndividualPairStatus.Bidirectional,
            StatePairVisibility.AllPairsExceptZoneSyncOnly => !IsZoneSyncOnlyPair,
            StatePairVisibility.Everyone => true,
            _ => false,
        };
    }

    public void UpdateVisibility(bool visible)
    {
        CachedPlayer?.UpdateVisibility(visible);
        DataHandler?.UpdateVisibility(visible);
    }

    public async Task Initialize(string ident, string playerName, uint homeWorldId, ulong contendId, CancellationToken cancellationToken)
    {
        await _creationSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(HashedCID, ident, StringComparison.Ordinal) || HasCachedPlayer)
            {
                return;
            }

            CreateCachedPlayer();
            CreateDataHandler();
            var cachedPlayer = CachedPlayer;
            if (cachedPlayer != null && !string.IsNullOrEmpty(playerName))
            {
                await cachedPlayer.Initialize(playerName, homeWorldId, contendId, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                var dataHandler = DataHandler;
                if (dataHandler != null)
                {
                    var handler = cachedPlayer.CharacterHandler;
                    if (handler != null)
                    {
                        await dataHandler.Initialize(handler, cancellationToken).ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Failed to Initialize pair!");
            }
            DisposeHandlers();

            throw;
        }
        finally
        {
            _creationSemaphore.Release();
        }
        _mediator.Publish(new EventMessage(new DataApplicationEvent(Guid.Empty, DataApplicationStatus.Waiting, PlayerName, UserData,
            nameof(Initialize), EventSeverity.Informational, $"Initialized {PairUIDName}, waiting for data from pair...")));
    }

    public void PublishEvent(string source, string message, EventSeverity severity = EventSeverity.Informational, bool coalesce = false)
    {
        _mediator.Publish(new EventMessage(new Event(PlayerName, UserData, source, severity, message), coalesce));
    }

    public bool HasSyncedResource(string gamePath, string filePath)
    {
        return DataHandler?.HasSyncedResource(gamePath, filePath) == true;
    }

    public bool CanCycleForVfx(string file)
    {
        return CanChangeAppearance && !IsAppearanceFiltered && DataHandler?.HasSyncedVfx(file) == true;
    }

    public Dictionary<PlayerChanges, bool> GetPairPlayerChanges()
    {
        return DataHandler?.GetPairPlayerChanges() ?? [];
    }

    public CharacterData? GetCopyOfPairCharacterData()
    {
        return DataHandler?.GetCopyOfPairCharacterData();
    }

    public Task<Dictionary<ObjectKind, List<FileReplacementData>>?> TryGetMissingFileReplacementData()
    {
        return DataHandler!.TryGetMissingFileReplacementData();
    }

    public bool TryStartFullDataApplication(Guid applId, bool overwriteRunningApplication = false)
    {
        return DataHandler?.TryStartDataApplication(applId, overwriteRunningApplication) ?? false;
    }

    public void EndDataApplication(Guid appId)
    {
        DataHandler?.EndDataApplcation(appId);
    }

    public Task ApplyAddonPluginUpdate(AddonPlugin plugin, CharacterData data, CancellationToken cancellationToken)
    {
        var handler = DataHandler;

        return CachedPlayer == null || handler == null ? Task.CompletedTask : handler.HandleOptionalPluginDataAsync(plugin, data, cancellationToken);
    }

    public Task ApplyDataAsync(Guid applicationBase, OnlineUserCharaDataDto data, long sequence, CancellationToken topLevelToken, bool forced = false, AppearanceLoadMode loadMode = AppearanceLoadMode.Normal)
    {
        var handler = DataHandler;
        if (CachedPlayer == null || handler == null)
        {
            _logger.LogDebug("Called to apply player data but CachedPlayer is null: {player} or DataHandler is null: {handler}", CachedPlayer == null, handler == null);

            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, $"Cannot apply data for {PairUIDName}, no cached player exists!");
        }

        return handler.ApplyCharacterDataAsync(applicationBase, data.CharaData, sequence, topLevelToken, forced, loadMode);
    }

    public ushort ObjectIndex => DataHandler?.ObjectIndex ?? ushort.MaxValue;
    public long AppearanceBytes { get; set; } = -1;
    public bool IsFilteredByAdaptiveVisibility => AppearanceFilterReasons.HasFlag(CharacterDataFilterReason.Adaptive);
    public long AppearanceTriangles { get; set; } = -1;
    public bool HasVisibilityOverride => PerformanceConfigurationManager.HasOverride(_serverConfigurationManager.CurrentNotesStorage().UIDsToOverrideVisibility, UserData);

    public void ForgetAppearance() => DataHandler?.ForgetAppearance();

    public void SetLoadingPriority(bool priority, string excludedExtension)
    {
        HasLoadingPriority = priority;
        if (!string.Equals(ExcludedExtension, excludedExtension, StringComparison.Ordinal))
        {
            ExcludedExtension = excludedExtension;
            ReapplyCachedData();
        }
    }

    public void ReapplyCachedData(bool forced = false, AppearanceLoadMode loadMode = AppearanceLoadMode.Normal)
    {
        if (HasCachedData)
        {
            Interlocked.Increment(ref _filterVersion);
            _mediator.Publish(new ReapplyCachedPairDataMessage(this, forced, loadMode));
        }
    }

    public bool SetIpcFilter(PairFilterType type)
    {
        var filters = _serverConfigurationManager.CurrentNotesStorage().IpcPairFilters;
        var uid = UserData.UID;
        bool changed;
        if (type == PairFilterType.None)
        {
            changed = filters.TryRemove(uid, out _);
        }
        else
        {
            changed = filters.TryGetValue(uid, out var current) ? current != type && filters.TryUpdate(uid, type, current) : filters.TryAdd(uid, type);
        }

        if (!changed)
        {
            return false;
        }

        _serverConfigurationManager.SaveNotes();

        return true;
    }

    public void FilterAppearance()
    {
        if (!CanFilterAppearance)
        {
            return;
        }

        _manualFilter = true;
        ReapplyCachedData();
    }

    public void ForceLoadAppearance(bool addOverrides = true)
    {
        if (!CanForceLoadAppearance)
        {
            return;
        }

        _manualFilter = false;
        SetIpcFilter(PairFilterType.None);
        if (addOverrides)
        {
            DataHandler?.AddPerformanceFilterOverrides(AppearanceFilterReasons);
        }

        ReapplyCachedData(loadMode: addOverrides ? AppearanceLoadMode.WithOverrides : AppearanceLoadMode.Once);
    }

    public Task ApplyCachedDataAsync(Guid applicationBase, CancellationToken topLevelToken, bool forceApplyCustomization = false, AppearanceLoadMode loadMode = AppearanceLoadMode.Normal)
    {
        var handler = DataHandler;
        if (CachedPlayer == null || handler == null)
        {
            _logger.LogDebug("Called to apply player data but CachedPlayer is null: {player} or DataHandler is null: {handler}", CachedPlayer == null, handler == null);

            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, "Pair was in an invalid state during cached data application");
        }

        return handler.ApplyCachedCharacterDataAsync(applicationBase, topLevelToken, forceApplyCustomization, loadMode);
    }

    public void MarkOnline(string ident)
    {
        _ident = ident;
    }

    public string? GetNote()
    {
        return _serverConfigurationManager.GetNoteForUid(UserData.UID);
    }

    public string GetPauseReason()
    {
        return PauseReasonText.FromPauseReason(_serverConfigurationManager.GetPauseReasonForUid(UserData.UID));
    }

    public bool HasAnyConnection()
    {
        return UserPair.Groups.Any() || UserPair.IndividualPairStatus != IndividualPairStatus.None;
    }

    public void MarkOffline(bool wait = true)
    {
        _ident = null;
        if (wait)
        {
            _creationSemaphore.Wait();
        }

        try
        {
            DisposeHandlers();
        }
        finally
        {
            if (wait)
            {
                _creationSemaphore.Release();
            }
        }
    }

    public void SetNote(string note)
    {
        _serverConfigurationManager.SetNoteForUid(UserData.UID, note);
    }

    public void SetIsUploading()
    {
        DataHandler?.SetUploading();
    }

    private void DisposeHandlers()
    {
        // data handler cleanup still needs the cached character for reverting, so do this one first
        var dataHandler = DataHandler;
        DataHandler = null;
        _manualFilter = false;
        try
        {
            dataHandler?.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to dispose data handler for {uid}", UserData.UID);
        }

        var player = CachedPlayer;
        CachedPlayer = null;
        try
        {
            player?.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to dispose cached player for {uid}", UserData.UID);
        }
    }

    private void CreateCachedPlayer()
    {
        if (CachedPlayer != null || !IsOnline)
        {
            return;
        }

        _logger.LogTrace("Creating cached player for {pair}", HashedCID);
        CachedPlayer = _cachedPlayerFactory.Create(this);
    }

    private void CreateDataHandler()
    {
        if (DataHandler != null || !IsOnline)
        {
            return;
        }

        _logger.LogTrace("Creating data handler for {pair}", HashedCID);
        DataHandler = _pairDataApplicationHandlerFactory.Create(this);
    }
}
