using Dalamud.Plugin.Services;
using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Enum;
using MareSynchronos.FileCache;
using MareSynchronos.Interop;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Configurations;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.PlayerData.Factories;
using MareSynchronos.PlayerData.Handlers;
using MareSynchronos.Services;
using MareSynchronos.Services.Configuration;
using MareSynchronos.Services.Events;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Utils;
using MareSynchronos.WebAPI.Files;
using Microsoft.Extensions.Logging;
using PlayerSync.Api;
using PlayerSync.FileCache;
using PlayerSync.Validation;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;

namespace MareSynchronos.PlayerData.Pairs;

public sealed partial class PairDataApplicationHandler : DisposableMediatorSubscriberBase
{
    private sealed record DataApplication
    {
        public required Guid ApplicationBase;
        public required CharacterData CharacterData;
        public required long Sequence;
        public required bool UseExperimentalRedraw;
        public bool IncrementalPlayer;
        public CharacterDataFilter Filter;
        public HashSet<string>? PlayerFilePaths;
        public HashSet<string>? VfxFiles;
        public HashSet<string>? ExcludedPaths;
        public bool SwapResources;
        public IpcCallerTweaks.ResourceHandler? Resources;
        public IpcCallerTweaks.ResourcePlan ResourcePlan;
        public ObjectKind[] ModdedKinds = [];
        public AppearanceCheck? Check;
        public bool ForceApplyCustomization = false;
        public bool FilesExcluded;
        public bool FilterInsteadOfPausing;
        public bool CheckThresholds;
        public AppearanceLoadMode LoadMode;
        public string? ExceededThreshold;
        public bool CheckedBeforeDownload;
        public Dictionary<string, FileCacheEntity?>? CheckedFiles;
        public CharacterDataFilterReason FilterReasons => Filter.AppearanceReasons;
        public bool IsAppearanceFiltered => Filter.FiltersAppearance;
        public Dictionary<ObjectKind, HashSet<PlayerChanges>> CharacterDataToUpdate = [];
        public bool UpdateManip => CharacterDataToUpdate.Values.Any(v => v.Contains(PlayerChanges.ModManip));
        public bool UpdateModdedPaths => CharacterDataToUpdate.Values.Any(v => v.Contains(PlayerChanges.ModFiles));

        public void FilterAppearance(CharacterDataFilterReason reason)
        {
            Filter.Exclude(CharacterDataParts.Appearance, reason);
            CharacterData = Filter.Apply(CharacterData);
        }
    }

    private static readonly SemaphoreSlim _dataApplicationGate = new(4, 4);
    private static readonly IImmutableList<string> FileExtensionsToValidate = [".avfx", ".tmb", ".pap", ".mdl"];
    private static readonly ConcurrentDictionary<string, byte> _filesThatHaveBeenVerifiedGood = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> _filesThatHaveBeenVerifiedBad = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<PlayerChanges, AddonPlugin> _playerChangesToAddonPlugin = new()
            {
                { PlayerChanges.Honorific, AddonPlugin.Honorific },
                { PlayerChanges.Heels, AddonPlugin.Heels },
                { PlayerChanges.Moodles, AddonPlugin.Moodles },
                { PlayerChanges.Loci, AddonPlugin.Loci },
                { PlayerChanges.PetNames, AddonPlugin.PetNames }
            };
    private static int _pendingDataIpcCounts = 0;

    private readonly DalamudUtilService _dalamudUtil;
    private readonly FileDownloadManager _downloadManager;
    private readonly FileCacheManager _fileDbManager;
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly IpcManager _ipcManager;
    private readonly PairDataApplicationManager _pairDataApplicationManager;
    private readonly PlayerPerformanceService _playerPerformanceService;
    private readonly PluginWarningNotificationService _pluginWarningNotificationManager;
    private readonly PlayerPerformanceConfigService _performanceConfig;
    private readonly PerformanceConfigurationManager _performanceConfigurationManager;
    private readonly MareConfigService _configService;
    private readonly ZoneSyncConfigService _zoneSyncConfig;
    private readonly IDataManager _dataManager;

    private readonly ICompressedAlternateManager _compressedAlternateManager;
    private readonly Dictionary<ObjectKind, Guid?> _customizeIds = [];
    private readonly HashSet<(ObjectKind Kind, PlayerChanges Change)> _appliedChanges = [];
    private readonly Dictionary<ObjectKind, (nint Address, ulong Id, uint BaseId)> _companions = [];
    private readonly Lock _cachedDataLock = new();
    private readonly Lock _dataApplicationRunningLock = new();
    // https://learn.microsoft.com/en-us/dotnet/api/system.collections.concurrent.concurrentdictionary-2.-ctor?view=net-10.0#system-collections-concurrent-concurrentdictionary-2-ctor(system-collections-generic-ienumerable((system-collections-generic-keyvaluepair((-0-1))))-system-collections-generic-iequalitycomparer((-0)))
    private readonly ConcurrentDictionary<ObjectKind, ConcurrentDictionary<PlayerChanges, double>> _frameworkTimings = 
        new(Enum.GetValues<ObjectKind>().Select(kind => 
        new KeyValuePair<ObjectKind, ConcurrentDictionary<PlayerChanges, double>>(kind,new ConcurrentDictionary<PlayerChanges, double>(Enum.GetValues<PlayerChanges>().Select(change => 
        new KeyValuePair<PlayerChanges, double>(change, 0d))))));

    private GameObjectHandler? _charaHandler;
    private ulong _contentId;
    private volatile CharacterData? _receivedData;
    private volatile CharacterData? _appliedData;
    private Guid? _penumbraCollection;
    private CancellationTokenSource? _dataApplicationCancellationTokenSource;
    private bool _forceApplyMods = false;
    private int _redrawOnNextApplication;
    private volatile bool _keepVanillaAppearance;
    private long _appliedVersion = -1;
    private long _receivedVersion = -1;
    private bool _isPairValid = false;
    private Guid? _runningApplicationId = null;
    private bool _initialized;
    private volatile bool _disposed;
    private volatile CharacterDataFilterReason _appliedAppearanceFilters;
    private volatile CharacterDataFilterReason _applyingAppearanceFilters;
    private volatile CharacterDataParts _excludedPlayerParts;
    private volatile CharacterDataParts _applyingPlayerParts;

    public PairDataApplicationHandler(ILogger<PairDataApplicationHandler> logger, Pair pair,
        GameObjectHandlerFactory gameObjectHandlerFactory,
        IpcManager ipcManager, FileDownloadManager transferManager,
        PluginWarningNotificationService pluginWarningNotificationManager,
        DalamudUtilService dalamudUtil,
        FileCacheManager fileDbManager, MareMediator mediator,
        PlayerPerformanceService playerPerformanceService,
        ICompressedAlternateManager compressedAlternateManager,
        MareConfigService configService,
        PlayerPerformanceConfigService performanceConfig,
        PerformanceConfigurationManager performanceConfigurationManager,
        ZoneSyncConfigService zoneSyncConfig,
        IDataManager dataManager,
        PairDataApplicationManager pairDataApplicationManager
        ) : base(logger, mediator)
    {
        Pair = pair;
        _gameObjectHandlerFactory = gameObjectHandlerFactory;
        _ipcManager = ipcManager;
        _pairDataApplicationManager = pairDataApplicationManager;
        _downloadManager = transferManager;
        _pluginWarningNotificationManager = pluginWarningNotificationManager;
        _dalamudUtil = dalamudUtil;
        _fileDbManager = fileDbManager;
        _playerPerformanceService = playerPerformanceService;
        _compressedAlternateManager = compressedAlternateManager;
        _performanceConfig = performanceConfig;
        _performanceConfigurationManager = performanceConfigurationManager;
        _dataManager = dataManager;
        _configService = configService;
        _zoneSyncConfig = zoneSyncConfig;

        Mediator.Subscribe<ResourceHandlerChangedMessage>(this, _ => RefreshResources());
        Mediator.Subscribe<PenumbraInitializedMessage>(this, (msg) => _pairDataApplicationManager.RunPairActionOnFrameworkThread(() =>
        {
            if (_disposed || !_pairDataApplicationManager.TrackPairOnFramework(this))
            {
                return;
            }

            _pendingAppearanceCheck = null;
            ReleaseResources();
            _registeredPaths = [];
            _registeredVfxFiles = null;
            _registeredMetadata = string.Empty;
            _appliedChanges.RemoveWhere(entry => entry.Change == PlayerChanges.ModFiles);
            _forceApplyMods = true;
            _penumbraCollection = _ipcManager.Penumbra.CreateTemporaryCollectionOnFramework(logger, Pair.UserData.UID);
            if (!pair.IsVisible && _charaHandler != null)
            {
                _charaHandler = null;
            }
        }).GetAwaiter().GetResult());

        Mediator.Subscribe<ClassJobChangedMessage>(this, (msg) =>
        {
            if (msg.GameObjectHandler == _charaHandler)
            {
                Interlocked.Exchange(ref _redrawOnNextApplication, 1);
            }
        });

        Mediator.Subscribe<PlayerIdleEndMessage>(this, _ =>
        {
            if (!Pair.IsVisible)
            {
                Logger.LogTrace("Removing deferred pair data for {uid} after IDLE has become ACTIVE.", Pair.UserData.UID);
                SetPairCharacterData(null);
            }
        });

        LastAppliedDataBytes = -1;
    }

    public CharacterData? ReceivedData => _receivedData;
    public bool HasCachedData => _receivedData != null;
    public bool HasDataApplicationTaskRunning
    {
        get
        {
            lock (_dataApplicationRunningLock)
            {
                return _runningApplicationId != null;
            }
        }
    }
    // Maps from hash in the last applied data to compressed hash
    public ConcurrentDictionary<string, string> ActiveCompressionRedirects { get; private set; } = new ConcurrentDictionary<string, string>();
    public IReadOnlyDictionary<ObjectKind, ConcurrentDictionary<PlayerChanges, double>> DataApplicationTiming => _frameworkTimings;
    public ConcurrentDictionary<string, string> MissingFiles { get; private set; } = new ConcurrentDictionary<string, string>();
    public long LastAppliedDataBytes { get; private set; }
    public bool IsZoneSyncLoadDelayed => _appliedVersion < 0 && Pair.CachedPlayer is { } player
        && Environment.TickCount64 - player.VisibleSinceTick < _zoneSyncConfig.Current.ZoneSyncPairLoadingDelaySeconds * 1000L && Pair.IsZoneSyncOnlyPair;

    public ushort ObjectIndex => _charaHandler?.ObjectIndex ?? ushort.MaxValue;

    public bool HasFilteredFiles { get; private set; }
    public bool HasFilterableTeleports => (!IsAppearanceFiltered || HasDataApplicationTaskRunning) && CharacterDataFilter.HasModdedTeleports(_receivedData);
    private bool IsFilteredByThreshold => _appliedAppearanceFilters.HasFlag(CharacterDataFilterReason.Threshold);
    private bool IsAppearanceFiltered => _appliedAppearanceFilters != CharacterDataFilterReason.None;
    public CharacterDataFilterReason AppearanceFilterReasons => _applyingAppearanceFilters | _appliedAppearanceFilters;
    public bool HasAppliedUnfilteredAppearance => _appliedData != null && !IsAppearanceFiltered;
    public DateTimeOffset? LastDataApplicationTime { get; private set; } = DateTimeOffset.MinValue;
    private Pair Pair { get; set; }
    private string PlayerName => Pair.PlayerName ?? string.Empty;
    private Task? _pairDownloadTask;

    public override string ToString()
    {
        return Pair == null ? base.ToString() ?? string.Empty : Pair.UserData.AliasOrUID + ":" + PlayerName + ":" + (Pair.IsVisible ? "HasChar" : "NoChar");
    }

    public async Task Initialize(GameObjectHandler charaHandler, CancellationToken cancellationToken)
    {
        if (_charaHandler != charaHandler)
        {
            _pendingAppearanceCheck = null;
        }

        _charaHandler = charaHandler;
        _contentId = charaHandler.ContentId;
        await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            if (_disposed || !_pairDataApplicationManager.TrackPairOnFramework(this))
            {
                return;
            }

            charaHandler.DrawCompleted += OnCharacterDrawCompleted;
            _penumbraCollection ??= _ipcManager.Penumbra.CreateTemporaryCollectionOnFramework(Logger, Pair.UserData.UID);
            var visibility = _dalamudUtil.GetFrameworkCharacterVisibilityByContentId(Pair.ContendId);
            if (visibility?.Ready == true)
            {
                _dalamudUtil.TryActOnFramework(Pair.ContendId, (chara, _) =>
                {
                    _ipcManager.Penumbra.AssignTemporaryCollection(Logger, _penumbraCollection.Value, chara.ObjectIndex);
                    if (charaHandler.ModelReady)
                    {
                        OnCharacterDrawCompleted(chara.ObjectIndex);
                    }
                }, out _);
            }
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (_initialized || _disposed || _pairDataApplicationManager.IsStopping)
        {
            return;
        }
        _initialized = true;
        Mediator.Subscribe<HonorificReadyMessage>(this, _ => ReapplyAddon(AddonPlugin.Honorific));
        Mediator.Subscribe<PetNamesReadyMessage>(this, _ => ReapplyAddon(AddonPlugin.PetNames));
        Mediator.Subscribe<LociReadyMessage>(this, _ => ReapplyAddon(AddonPlugin.Loci));
    }

    // When a pair enters or exits the ObjectTable frame-to-frame, we treat that has "visible" vs not
    // If they are mid data application then become no longer visible, we need to stop processing their data
    // It is very important to keep and honor the CTokens throughout the pipeline
    public void UpdateVisibility(bool visible)
    {
        if (!visible)
        {
            ForgetAppearance();
            if (_isPairValid)
            {
                _isPairValid = false;
                var cts = Interlocked.Exchange(ref _dataApplicationCancellationTokenSource, null);
                if (cts != null)
                {
                    try
                    {
                        // We need to wait for the cancelled tasks to resolve before disposing of the CT
                        // We really want to preserve a predictable state for a pair at all times
                        _ = cts.CancelAsync().ContinueWith((_) => cts.Dispose(), TaskScheduler.Default);
                    }
                    catch (ObjectDisposedException)
                    {
                        //
                    }
                }
            }

            if (_ipcManager.Tweaks.Resources != null)
            {
                _ = _pairDataApplicationManager.RunPairActionOnFrameworkThread(() =>
                {
                    if (!Pair.IsVisible)
                    {
                        ReleaseResources();
                    }
                });
            }

            return;
        }

        if (visible && !_isPairValid)
        {
            _isPairValid = true;

            // It is questionable how much of this is needed vs letter Glam/Pen handle it with cached player state
            // This at least validates any file issues, but realistically this should be reviewed in depth
            if (HasCachedData)
            {
                Logger.LogDebug("Pair {pair} has cached data {data}", Pair.PairUIDName, HasCachedData);
                // this is OK because it is not a SameThreadMessage
                Mediator.Publish(new ReapplyCachedPairDataMessage(Pair, ForceApplyMods: true));
            }
        }
    }

    public void AddPerformanceFilterOverrides(CharacterDataFilterReason filters)
    {
        if (filters.HasFlag(CharacterDataFilterReason.ModFiltering))
        {
            // ForceLoadAppearance already reapplies the pair after all overrides are saved
            _performanceConfigurationManager.ChangeOverride(PairOverrideList.ModFiltering, Pair.UserData, add: true, reapply: false);
        }

        if (filters.HasFlag(CharacterDataFilterReason.Threshold))
        {
            _performanceConfigurationManager.ChangeOverride(PairOverrideList.AutoThresholdPausing, Pair.UserData, add: true, reapply: false);
        }

        if ((filters & (CharacterDataFilterReason.Ipc | CharacterDataFilterReason.Adaptive)) != CharacterDataFilterReason.None)
        {
            _performanceConfigurationManager.ChangeOverride(PairOverrideList.PairVisibility, Pair.UserData, add: true, reapply: false);
        }
    }

    public async Task<Dictionary<ObjectKind, List<FileReplacementData>>?> TryGetMissingFileReplacementData()
    {
        var cachedData = _appliedData;
        if (cachedData == null)
        {
            return null;
        }

        Dictionary<ObjectKind, List<FileReplacementData>> returnData = [];

        HashSet<string> hashes = cachedData.FileReplacements.Values
            .SelectMany(f => f)
            .Where(f => string.IsNullOrWhiteSpace(f.FileSwapPath) && !string.IsNullOrWhiteSpace(f.Hash))
            .Select(f => f.Hash)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (hashes.Count == 0)
        {
            return returnData;
        }

        var fileCachesByHash = await _fileDbManager.GetFirstFileCacheEntitiesByHashes(hashes, CancellationToken.None).ConfigureAwait(false);

        foreach (var fileReplacements in cachedData.FileReplacements)
        {
            List<FileReplacementData>? missingFiles = null;

            foreach (var fileReplacement in fileReplacements.Value)
            {
                if (!string.IsNullOrWhiteSpace(fileReplacement.FileSwapPath) || string.IsNullOrWhiteSpace(fileReplacement.Hash))
                {
                    continue;
                }

                if (fileCachesByHash.TryGetValue(fileReplacement.Hash, out var fileCache) && fileCache != null)
                {
                    continue;
                }

                missingFiles ??= [];
                missingFiles.Add(fileReplacement);
            }

            if (missingFiles != null)
            {
                returnData[fileReplacements.Key] = missingFiles;
            }
        }

        return returnData;
    }

    public bool TryStartDataApplication(Guid appId, bool overwriteRunningApplication = false)
    {
        lock (_dataApplicationRunningLock)
        {
            if (_runningApplicationId != null && !overwriteRunningApplication)
            {
                Logger.LogTrace("Tried to start data application but cannot! Running: {id} Called: {cid} Overwrite: {overwrite}",
                    _runningApplicationId, appId, overwriteRunningApplication);

                return false;
            }

            Logger.LogTrace("Start for data application Id: {id} Overwrite: {overwrite}", appId, overwriteRunningApplication);
            _applyingAppearanceFilters = CharacterDataFilterReason.None;
            _applyingPlayerParts = CharacterDataParts.None;
            _runningApplicationId = appId;

            return true;
        }
    }

    public void EndDataApplcation(Guid appId)
    {
        lock (_dataApplicationRunningLock)
        {
            if (_runningApplicationId == appId)
            {
                Logger.LogTrace("End for data application {id}", appId);
                _applyingAppearanceFilters = CharacterDataFilterReason.None;
                _applyingPlayerParts = CharacterDataParts.None;
                _runningApplicationId = null;
            }
            else
            {
                Logger.LogTrace("End for data application called for a different application id! Running: {id} Called: {cid}", _runningApplicationId, appId);
            }
        }
    }

    public Dictionary<PlayerChanges, bool> GetPairPlayerChanges()
    {
        var cachedData = _receivedData;

        return new Dictionary<PlayerChanges, bool>
        {
            [PlayerChanges.ModFiles] = cachedData?.FileReplacements.GetValueOrDefault(ObjectKind.Player)?.Count > 0,
            [PlayerChanges.Glamourer] = !string.IsNullOrWhiteSpace(cachedData?.GlamourerData.GetValueOrDefault(ObjectKind.Player)),
            [PlayerChanges.Customize] = !string.IsNullOrWhiteSpace(cachedData?.CustomizePlusData.GetValueOrDefault(ObjectKind.Player)),
            [PlayerChanges.Loci] = !string.IsNullOrWhiteSpace(cachedData?.LociData.GetValueOrDefault(ObjectKind.Player)),
            [PlayerChanges.Heels] = !string.IsNullOrWhiteSpace(cachedData?.HeelsData),
            [PlayerChanges.Honorific] = !string.IsNullOrWhiteSpace(cachedData?.HonorificData),
            [PlayerChanges.Moodles] = !string.IsNullOrWhiteSpace(cachedData?.MoodlesData),
            [PlayerChanges.PetNames] = !string.IsNullOrWhiteSpace(cachedData?.PetNamesData)
        };
    }

    public void SetUploading(bool isUploading = true)
    {
        Logger.LogTrace("Setting {this} uploading {uploading}", this, isUploading);
        if (_charaHandler != null)
        {
            Mediator.Publish(new PlayerUploadingMessage(_charaHandler, isUploading));
        }
    }

    public CharacterData? GetCopyOfPairCharacterData(bool appliedOnly = false)
    {
        return (appliedOnly ? _appliedData : _receivedData)?.DeepClone();
    }

    public async Task HandleOptionalPluginDataAsync(AddonPlugin plugin, CharacterData charaData, CancellationToken cancellationToken, bool fromFullUpdate = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || _receivedData is not { } source)
        {
            return;
        }

        var (change, part, data) = charaData.GetAddon(plugin);
        if (!fromFullUpdate && plugin == AddonPlugin.Loci && (source.LociData.Keys.Any(kind => kind != ObjectKind.Player) || charaData.LociData.Keys.Any(kind => kind != ObjectKind.Player)))
        {
            _receivedData = source.WithAddon(plugin, charaData);
            Pair.ReapplyCachedData();

            return;
        }

        if (!fromFullUpdate && !string.Equals(source.GetAddon(plugin).Data, data, StringComparison.Ordinal))
        {
            _receivedData = source.WithAddon(plugin, charaData);
        }

        if (_appliedData is not { } applied || _charaHandler == null || !Pair.IsVisible || ExcludesAddon(part))
        {
            string reason = ExcludesAddon(part) ? "while filtering is active" : "until the player is available";
            Pair.PublishEvent(nameof(PairDataApplicationHandler), $"{plugin} data cached {reason}.", coalesce: true);

            return;
        }

        if (string.Equals(applied.GetAddon(plugin).Data, data, StringComparison.Ordinal))
        {
            return;
        }

        if (plugin == AddonPlugin.Honorific && !string.IsNullOrEmpty(data))
        {
            try
            {
                data = Encoding.UTF8.GetString(Convert.FromBase64String(data));
            }
            catch (FormatException)
            {
                Pair.PublishEvent(nameof(PairDataApplicationHandler), "Unable to apply Honorific data.", EventSeverity.Warning, coalesce: true);
                throw;
            }
        }

        bool? updated = false;
        await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            if (!_disposed && !ExcludesAddon(part) && Pair.IsVisible)
            {
                updated = ApplyAddonOnFramework(change, data);
            }
        }, cancellationToken: cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        if (updated == false)
        {
            Pair.PublishEvent(nameof(PairDataApplicationHandler), $"Unable to apply {plugin} data.", EventSeverity.Warning, coalesce: true);

            return;
        }

        _appliedData = applied.WithAddon(plugin, charaData);
        string message = updated == null ? $"No {plugin} changes to apply." : string.IsNullOrEmpty(data) ? $"{plugin} data cleared." : $"{plugin} data applied.";
        Pair.PublishEvent(nameof(PairDataApplicationHandler), message, coalesce: true);
    }

    public async Task ApplyCharacterDataAsync(Guid applicationBase, CharacterData characterData, long sequence, CancellationToken topLevelToken, bool forceApplyCustomization = false,
        AppearanceLoadMode loadMode = AppearanceLoadMode.Normal, bool cached = false)
    {
        topLevelToken.ThrowIfCancellationRequested();
        if (characterData == null)
        {
            Logger.LogWarning("[BASE-{appBase}] Tried to apply character data for {pair} but character data was null!", applicationBase, Pair.PairUIDName);

            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, "Pair was in an invalid state during cached data application");
        }
        if (sequence < _appliedVersion)
        {
            Logger.LogTrace("[REDRAW] [BASE-{appBase}] Skipping outdated character data sequence {sequence}; current sequence is {current}", applicationBase, sequence, _appliedVersion);

            return;
        }

        var applicationCts = new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(applicationCts.Token, topLevelToken);
        Interlocked.Exchange(ref _dataApplicationCancellationTokenSource, applicationCts).CancelDispose();
        if (_disposed)
        {
            Interlocked.Exchange(ref _dataApplicationCancellationTokenSource, null).CancelDispose();
        }

        var linkedToken = linkedCts.Token;
        linkedToken.ThrowIfCancellationRequested();
        lock (_cachedDataLock)
        {
            linkedToken.ThrowIfCancellationRequested();
            if (sequence < _receivedVersion || (cached && _receivedData != characterData))
            {
                return;
            }

            _receivedData = characterData;
            _receivedVersion = sequence;
        }

        int filterVersion = Pair.FilterVersion;
        var performanceConfig = _performanceConfig.Current;
        var ipcFilter = Pair.IpcFilter;
        var filter = CharacterDataFilter.Create(Pair, _configService.Current, _zoneSyncConfig.Current, loadMode, ipcFilter);
        if (loadMode == AppearanceLoadMode.AdaptiveFilter)
        {
            if (!filter.FiltersAppearance && _pairDataApplicationManager.AdaptiveEnabled && !_pairDataApplicationManager.BypassAdaptiveFiltering(Pair))
            {
                filter.Exclude(CharacterDataParts.Appearance, CharacterDataFilterReason.Adaptive);
            }

            loadMode = AppearanceLoadMode.Normal;
        }

        bool filterInsteadOfPausing = !filter.FiltersAll && performanceConfig.AutoPausePlayersExceedingThresholds && performanceConfig.FilterPairDataExceedingThresholds;
        if (filterInsteadOfPausing && filter.FiltersAppearance && IsFilteredByThreshold && !_performanceConfigurationManager.HasOverride(PairOverrideList.AutoThresholdPausing, Pair.UserData))
        {
            filter.Exclude(CharacterDataParts.Appearance, CharacterDataFilterReason.Threshold);
        }

        var excluded = !filter.FiltersAppearance && Pair.ExcludedExtension is { Length: > 0 } extension ? filter.ExcludeExtension(extension) : null;
        DataApplication dataApplication = new()
        {
            ExcludedPaths = excluded,
            ApplicationBase = applicationBase,
            CharacterData = filter.Apply(characterData),
            Sequence = sequence,
            UseExperimentalRedraw = _configService.Current.ExperimentalRedrawEnabled,
            ForceApplyCustomization = forceApplyCustomization,
            LoadMode = loadMode,
            Filter = filter,
            FilterInsteadOfPausing = filterInsteadOfPausing,
            CheckThresholds = filterInsteadOfPausing || (cached && performanceConfig.AutoPausePlayersExceedingThresholds)
        };

        if (!dataApplication.UseExperimentalRedraw && _pendingAppearanceCheck != null)
        {
            _forceApplyMods = true;
            _pendingAppearanceCheck = null;
        }

        if (!filter.FiltersAppearance && dataApplication.CharacterData.FileReplacements != characterData.FileReplacements)
        {
            Pair.PublishEvent(nameof(PairDataApplicationHandler), "Some files were excluded by permissions or filtering settings.", coalesce: true);
        }

        _applyingPlayerParts = filter.ExcludedFor(ObjectKind.Player);
        var appliedData = _appliedData;
        ValidatePairDataApplicationReadiness(dataApplication, appliedData, linkedToken);

        if ((!cached || !_pairDataApplicationManager.AdaptiveEnabled) && _pendingAppearanceCheck == null && !dataApplication.CheckThresholds && !dataApplication.IsAppearanceFiltered
            && !IsAppearanceFiltered && !_keepVanillaAppearance && _applyingPlayerParts == _excludedPlayerParts && appliedData != null
            && dataApplication.CharacterDataToUpdate.Count == 1 && dataApplication.CharacterDataToUpdate.TryGetValue(ObjectKind.Player, out var playerChanges) && playerChanges.Count == 1)
        {
            var playerChange = playerChanges.First();
            if (_playerChangesToAddonPlugin.TryGetValue(playerChange, out var plugin))
            {
                await HandleOptionalPluginDataAsync(plugin, dataApplication.CharacterData, linkedToken, fromFullUpdate: true).ConfigureAwait(false);
                linkedToken.ThrowIfCancellationRequested();
                HasFilteredFiles = dataApplication.CharacterData.FileReplacements != characterData.FileReplacements;
                _appliedVersion = sequence;
                LastDataApplicationTime = DateTimeOffset.UtcNow;
                Logger.LogTrace("[REDRAW] [BASE-{appId}] Running fast path for addon {addon} for {pair}", applicationBase, playerChange, Pair.PairUIDName);
                Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Completed, Pair.PlayerName,
                    Pair.UserData, nameof(HandleOptionalPluginDataAsync), EventSeverity.Informational, $"Finished processing addon data {playerChange} for {Pair.PairUIDName}")));

                return;
            }
        }

        Dictionary<(string GamePath, string? Hash), string>? moddedPaths = null;
        if (!dataApplication.IsAppearanceFiltered)
        {
            try
            {
                moddedPaths = await DownloadAndVerifyCharacterModFilesAsync(dataApplication, filterVersion, linkedToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not PairDataApplicationException && !linkedToken.IsCancellationRequested)
            {
                Pair.PublishEvent(nameof(PairDataApplicationHandler), "File download failed.", EventSeverity.Error, coalesce: true);
                throw;
            }
        }

        linkedToken.ThrowIfCancellationRequested();

        if (Pair.FilterVersion != filterVersion)
        {
            return;
        }

        if (!dataApplication.CheckedBeforeDownload && !filter.FiltersAll && (cached || moddedPaths != null || dataApplication.IsAppearanceFiltered))
        {
            CheckHeight(applicationBase, characterData);
        }

        if (!dataApplication.CheckedBeforeDownload && !dataApplication.IsAppearanceFiltered && loadMode != AppearanceLoadMode.Once && _pairDataApplicationManager.AdaptiveEnabled)
        {
            await CheckAdaptiveAppearanceAsync(dataApplication, filterVersion, linkedToken).ConfigureAwait(false);
            linkedToken.ThrowIfCancellationRequested();
            if (_disposed || !Pair.CanChangeAppearance || Pair.FilterVersion != filterVersion)
            {
                return;
            }
        }

        bool startedThresholdFiltering = dataApplication.ExceededThreshold != null && !IsFilteredByThreshold;
        bool startedAppearanceFiltering = dataApplication.IsAppearanceFiltered && (!IsAppearanceFiltered || !_keepVanillaAppearance);
        if (dataApplication.IsAppearanceFiltered)
        {
            _applyingAppearanceFilters = dataApplication.FilterReasons;
            _applyingPlayerParts = dataApplication.Filter.ExcludedFor(ObjectKind.Player);

            var updates = dataApplication.CharacterData.CheckUpdatedData(applicationBase, appliedData, Logger, Pair.CachedPlayer!, forceApplyCustomization, forceApplyMods: false,
                useExperimentalRedraw: dataApplication.UseExperimentalRedraw);
            if (startedAppearanceFiltering || forceApplyCustomization)
            {
                foreach (var kind in characterData.GlamourerData.Keys.Concat(_customizeIds.Keys).Append(ObjectKind.Player).Distinct())
                {
                    if (!updates.TryGetValue(kind, out var changes))
                    {
                        updates[kind] = changes = [];
                    }
                    changes.UnionWith([PlayerChanges.Glamourer, PlayerChanges.Customize]);
                }

                Logger.LogTrace("[REDRAW] app: {app} uid: {uid} force redraw for appearance filter reasons: {reasons} entering: {entering} forceCustomization: {force}",
                    applicationBase, Pair.UserData.UID, dataApplication.FilterReasons, startedAppearanceFiltering, forceApplyCustomization);
                updates[ObjectKind.Player].UnionWith([PlayerChanges.ModFiles, PlayerChanges.ModManip, PlayerChanges.Heels, PlayerChanges.ForcedRedraw]);
            }

            dataApplication.CharacterDataToUpdate = updates;
            moddedPaths = updates.Count == 0 ? null : [];
        }
        else if (_keepVanillaAppearance && !_applyingPlayerParts.HasFlag(CharacterDataParts.Glamourer))
        {
            // keep the vanilla locked until the player's replacement data is ready
            if (!dataApplication.CharacterDataToUpdate.TryGetValue(ObjectKind.Player, out var changes))
            {
                dataApplication.CharacterDataToUpdate[ObjectKind.Player] = changes = [];
            }
            changes.Add(PlayerChanges.Glamourer);
            moddedPaths ??= [];
        }

        // An incremental snapshot can be superseded until it starts changing the pair's appearance
        if (dataApplication.IncrementalPlayer && !dataApplication.IsAppearanceFiltered && _pairDataApplicationManager.HasNewerFullUpdate(Pair, sequence))
        {
            return;
        }

        if (moddedPaths != null)
        {
            if (!dataApplication.IsAppearanceFiltered)
            {
                await ValidateCharacterModFilesAsync(dataApplication, moddedPaths, linkedToken).ConfigureAwait(false);
            }

            if (Pair.FilterVersion != filterVersion)
            {
                return;
            }

            await ApplyDataApplicationAsync(dataApplication, moddedPaths, linkedToken).ConfigureAwait(false);
        }
        else
        {
            Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Completed,
                Pair.PlayerName, Pair.UserData, nameof(DownloadAndVerifyCharacterModFilesAsync), EventSeverity.Informational,
                $"Pair {Pair.PairUIDName} has no updates to apply.")));
        }

        if (!dataApplication.IsAppearanceFiltered && !_keepVanillaAppearance && _pendingAppearanceCheck is { } check)
        {
            await VerifyAppearanceUpdateAsync(dataApplication, check, linkedToken).ConfigureAwait(false);
        }

        linkedToken.ThrowIfCancellationRequested();
        var previousFilters = _appliedAppearanceFilters;
        SetPairCharacterData(dataApplication, linkedToken);
        if (!dataApplication.IsAppearanceFiltered && dataApplication.ExcludedPaths != null && !dataApplication.UpdateModdedPaths && !dataApplication.UpdateManip)
        {
            RefreshResources(dataApplication.ExcludedPaths);
        }

        _registrationUncommitted = false;
        _appliedVersion = sequence;
        LastDataApplicationTime = DateTimeOffset.UtcNow;

        if (dataApplication.IsAppearanceFiltered)
        {
            if (previousFilters != dataApplication.FilterReasons && dataApplication.ExceededThreshold == null)
            {
                string message = dataApplication.FilterReasons.HasFlag(CharacterDataFilterReason.Manual) || ipcFilter != PairFilterType.None ? "Appearance filtered manually."
                    : dataApplication.FilterReasons.HasFlag(CharacterDataFilterReason.Adaptive) ? "Appearance filtered by Adaptive Pair Visibility." : "Appearance filtered by your filtering settings.";
                Pair.PublishEvent(nameof(PairDataApplicationHandler), message);
            }
            else if (!cached && previousFilters == dataApplication.FilterReasons)
            {
                Pair.PublishEvent(nameof(PairDataApplicationHandler), "Character data updated while appearance filtering is active.", coalesce: true);
            }
        }
        else if (_pendingAppearanceCheck == null)
        {
            string message;
            if (loadMode != AppearanceLoadMode.Normal)
            {
                message = loadMode == AppearanceLoadMode.Once ? "Appearance restored without adding an override." : "Appearance force loaded.";
            }
            else if (previousFilters != CharacterDataFilterReason.None)
            {
                message = "Appearance filtering removed.";
            }
            else if (dataApplication.FilesExcluded)
            {
                message = "Character data applied with some files excluded.";
            }
            else if (moddedPaths == null)
            {
                message = "Character data is already up to date.";
            }
            else
            {
                message = cached ? "Cached character data applied successfully." : "Character data applied successfully.";
            }

            Pair.PublishEvent(nameof(PairDataApplicationHandler), message);
        }

        if (startedThresholdFiltering && dataApplication.ExceededThreshold != null)
        {
            var message = $"Player {Pair.PlayerName} ({Pair.UserData.AliasOrUID}) exceeded your configured {dataApplication.ExceededThreshold}. Their appearance has been filtered.";
            Mediator.Publish(new EventMessage(new Event(Pair.PlayerName, Pair.UserData, nameof(PairDataApplicationHandler), EventSeverity.Warning, message)));
            if (performanceConfig.WarnOnPausedExceedingThresholds)
            {
                Mediator.Publish(new NotificationMessage("Pair appearance filtered", message, NotificationType.Warning));
            }
        }
    }

    public Task ApplyCachedCharacterDataAsync(Guid applicationBase, CancellationToken topLevelToken, bool forceApplyCustomization = false,
        AppearanceLoadMode loadMode = AppearanceLoadMode.Normal)
    {
        var charaData = _receivedData;
        if (charaData == null)
        {
            Logger.LogWarning("[BASE-{appId}] Called to apply cached data for {pair} but no cached or pending data exists", applicationBase, Pair.PairUIDName);

            return Task.CompletedTask;
        }

        return ApplyCharacterDataAsync(applicationBase, charaData, _receivedVersion, topLevelToken, forceApplyCustomization, loadMode, cached: true);
    }

    public void ForgetAppearance() => _pairDataApplicationManager.ForgetAppearance(Pair);

    public void RevertOnFramework()
    {
        var contentId = _contentId != 0 ? _contentId : Pair.ContendId;
        var name = string.IsNullOrEmpty(PlayerName) ? _charaHandler?.Name ?? string.Empty : PlayerName;
        try
        {
            if (_registeredMetadata.Length != 0)
                _appliedChanges.Add((ObjectKind.Player, PlayerChanges.ModManip));

            foreach (var (kind, profile) in _customizeIds)
            {
                if (profile.HasValue) _appliedChanges.Add((kind, PlayerChanges.Customize));
            }

            _pairDataApplicationManager.RevertOrQueuePairOnFramework(contentId, name, Pair.UserData, Guid.NewGuid(), _penumbraCollection, _customizeIds.Values, _appliedChanges, _companions);
        }
        catch (Exception ex)
        {
            Pair.PublishEvent(nameof(PairDataApplicationHandler), "Could not fully restore the original appearance.", EventSeverity.Warning, coalesce: true);
            Logger.LogWarning(ex, "Error reverting {name}", name);
        }
        finally
        {
            ReleaseResources();
            _penumbraCollection = null;
            _appliedChanges.Clear();
            SetPairCharacterData(null);
        }
    }

    private bool ExcludesAddon(CharacterDataParts part) => ((_excludedPlayerParts | _applyingPlayerParts) & part) != CharacterDataParts.None;

    private void ReapplyAddon(AddonPlugin plugin)
    {
        if (_receivedData is not { } source)
        {
            return;
        }

        var (change, part, data) = source.GetAddon(plugin);
        if (ExcludesAddon(part) || string.IsNullOrEmpty(data))
        {
            return;
        }

        if (plugin == AddonPlugin.Honorific)
        {
            data = Encoding.UTF8.GetString(Convert.FromBase64String(data));
        }

        _ = _pairDataApplicationManager.RunPairActionOnFrameworkThread(() =>
        {
            if (!_disposed && !ExcludesAddon(part) && _receivedData is { } current && string.Equals(current.GetAddon(plugin).Data, source.GetAddon(plugin).Data, StringComparison.Ordinal))
            {
                ApplyAddonOnFramework(change, data, register: true);
            }
        });
    }

    private bool? ApplyPlayerAddonOnFramework(PlayerChanges change, ushort index, nint address, string data)
    {
        var key = (ObjectKind.Player, change);
        bool clear = string.IsNullOrEmpty(data);
        if (clear && !_appliedChanges.Contains(key))
        {
            return null;
        }

        bool applied = change switch
        {
            PlayerChanges.Honorific => _ipcManager.Honorific.SetTitleOnFramework(index, data),
            PlayerChanges.Heels => _ipcManager.Heels.SetOffsetForPlayerOnFramework(index, data),
            PlayerChanges.Moodles => clear ? _ipcManager.Moodles.RevertStatusOnFramework(address) : _ipcManager.Moodles.SetStatusOnFramework(address, data),
            PlayerChanges.PetNames => _ipcManager.PetNames.SetPlayerDataOnFramework(index, data),
            _ => false
        };

        if (!applied)
        {
            return false;
        }

        // Heels uses the registration IPC even when the supplied offset is empty
        if (clear && change != PlayerChanges.Heels)
        {
            _appliedChanges.Remove(key);
        }
        else
        {
            _appliedChanges.Add(key);
        }

        return true;
    }

    private bool UnregisterLociOnFramework(ObjectKind kind, nint address)
    {
        return kind == ObjectKind.Player ? _ipcManager.Loci.UnregisterActorFromFramework(address) : _ipcManager.Loci.UnregisterBuddyFromFramework(PlayerName, address);
    }

    private bool RegisterLociOnFramework(ObjectKind kind, nint address)
    {
        if (!_ipcManager.Loci.RegisterActorOnFramework(address))
        {
            return false;
        }

        _appliedChanges.Add((kind, PlayerChanges.Loci));

        return true;
    }

    private bool? ApplyAddonOnFramework(PlayerChanges change, string data, bool register = false)
    {
        if (!_pairDataApplicationManager.TryRevertPendingPairOnFramework(Pair.ContendId, ObjectKind.Player)
            || !_dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(Pair.ContendId, out var address, out var index))
        {
            return false;
        }

        if (change == PlayerChanges.Loci)
        {
            bool registered = (!register && _appliedChanges.Contains((ObjectKind.Player, change))) || RegisterLociOnFramework(ObjectKind.Player, address);

            return registered ? _ipcManager.Loci.SetActorManagerOnFramework(address, data) : false;
        }

        return ApplyPlayerAddonOnFramework(change, index, address, data);
    }

    private void SetPairCharacterData(DataApplication? application, CancellationToken cancellationToken = default)
    {
        lock (_cachedDataLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (application == null)
            {
                _receivedData = null;
            }

            _appliedData = application?.CharacterData;
            HasFilteredFiles = application is { IsAppearanceFiltered: false } && application.CharacterData.FileReplacements != _receivedData?.FileReplacements;
            _excludedPlayerParts = application?.Filter.ExcludedFor(ObjectKind.Player) ?? CharacterDataParts.None;
            _appliedAppearanceFilters = application?.FilterReasons ?? CharacterDataFilterReason.None;
        }
    }

    private void ValidatePairDataApplicationReadiness(DataApplication dataApplication, CharacterData? cachedData, CancellationToken cancellationToken)
    {
        Logger.LogTrace("[BASE-{appBase}] {method} {pair}", dataApplication.ApplicationBase, nameof(ValidatePairDataApplicationReadiness), Pair.PairUIDName);
        cancellationToken.ThrowIfCancellationRequested();

        var applicationBase = dataApplication.ApplicationBase;
        var characterData = dataApplication.CharacterData;
        var forceApplyCustomization = dataApplication.ForceApplyCustomization;

        Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Starting,
            Pair.PlayerName, Pair.UserData, nameof(ValidatePairDataApplicationReadiness), EventSeverity.Informational,
            $"Preparing to start data application for {Pair.PairUIDName}")));

        // Check if we are in combat or performing and need to defer pair loading
        if ((_configService.Current.AutoPauseDataApplicationWhenPerforming && _dalamudUtil.IsPerforming) || _dalamudUtil.IsInCombat)
        {
            Logger.LogDebug("[BASE-{appBase}] Received data but player is in combat or performing", applicationBase);
            SetUploading(isUploading: false);

            throw new PairDataApplicationException(PairDataExceptionReason.CombatOrPerformance,
                "Character data application deferred because the player is in combat or performing.");
        }

        // Check if the pair has become an invalid state and we need to defer loading
        if (_charaHandler == null || !Pair.IsVisible)
        {
            Logger.LogTrace("[REDRAW] [BASE-{appBase}] Received data but player was in invalid state, charaHandlerIsNull: {charaIsNull}, playerPointerIsNull: {ptrIsNull}",
                applicationBase, _charaHandler == null, !Pair.IsVisible);

            var hasDiffMods = characterData.CheckUpdatedData(applicationBase, cachedData, Logger,
                Pair.CachedPlayer!, forceApplyCustomization, forceApplyMods: false, useExperimentalRedraw: dataApplication.UseExperimentalRedraw)
                .Any(p => p.Value.Contains(PlayerChanges.ModManip) || p.Value.Contains(PlayerChanges.ModFiles));

            _forceApplyMods = hasDiffMods || _forceApplyMods || (!Pair.IsVisible && !HasCachedData);

            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, "Character data application deferred due to invalid pair state.");
        }

        // Reset pair upload status
        SetUploading(isUploading: false);

        Logger.LogTrace("[REDRAW] [BASE-{appbase}] Applying data for {player}, forceApplyCustomization: {forced}, forceApplyMods: {forceMods}",
            applicationBase, this, forceApplyCustomization, _forceApplyMods);

        // More safety/sanity checks
        if (_dalamudUtil.IsInCutscene || _dalamudUtil.IsInGpose || !_ipcManager.Penumbra.APIAvailable || !_ipcManager.Glamourer.APIAvailable)
        {
            Logger.LogDebug("[REDRAW] [BASE-{appbase}] Application of data for {player} while in cutscene/gpose or Penumbra/Glamourer unavailable, returning", applicationBase, this);

            throw new PairDataApplicationException(PairDataExceptionReason.GposeOrCutscene, "Character data application deferred because the player is in a cutscene or gposing.");
        }

        if (dataApplication.IsAppearanceFiltered || (characterData == cachedData && !_registrationUncommitted && !_forceApplyMods && !forceApplyCustomization))
        {
            return;
        }

        Pair.PublishEvent(nameof(PairDataApplicationHandler), "Applying character data.");

        Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Processing, Pair.PlayerName, Pair.UserData, nameof(ValidatePairDataApplicationReadiness), EventSeverity.Informational,
                $"Processing data for {Pair.PairUIDName}.")));

        _forceApplyMods |= forceApplyCustomization || _registrationUncommitted;
        dataApplication.IncrementalPlayer = dataApplication.UseExperimentalRedraw && cachedData != null && HasAppliedUnfilteredAppearance && !_forceApplyMods
            && dataApplication.LoadMode == AppearanceLoadMode.Normal && !IsAppearanceFiltered && !_keepVanillaAppearance;

        dataApplication.CharacterDataToUpdate = characterData.CheckUpdatedData(applicationBase, cachedData ?? new(), Logger, Pair.CachedPlayer!, forceApplyCustomization, _forceApplyMods,
            dataApplication.UseExperimentalRedraw, dataApplication.IncrementalPlayer);
        var charaDataToUpdate = dataApplication.CharacterDataToUpdate;

        if (_charaHandler != null && _forceApplyMods)
        {
            _forceApplyMods = false;
        }

        // Redraw if the pair changed jobs (as noted by their GameObjectHandler)
        if (charaDataToUpdate.TryGetValue(ObjectKind.Player, out var player) && Interlocked.Exchange(ref _redrawOnNextApplication, 0) == 1)
        {
            Logger.LogDebug("[REDRAW] app: {app} uid: {uid} force redraw after job change", applicationBase, Pair.UserData.UID);
            dataApplication.IncrementalPlayer = false;
            player.Add(PlayerChanges.ForcedRedraw);
        }
        else if (dataApplication.IncrementalPlayer && player?.Contains(PlayerChanges.ModFiles) == true
            && charaDataToUpdate.Any(entry => entry.Key != ObjectKind.Player && entry.Value.Contains(PlayerChanges.ModFiles)))
        {
            // The temporary collection is shared with companions. Only verify the player's part of a mixed update
            dataApplication.PlayerFilePaths = cachedData!.FileReplacements.GetValueOrDefault(ObjectKind.Player, []).Concat(characterData.FileReplacements.GetValueOrDefault(ObjectKind.Player, []))
                .SelectMany(file => file.GamePaths).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        // Check for any pair data for optional plugins that we don't have installed/enabled
        if (charaDataToUpdate.TryGetValue(ObjectKind.Player, out var playerChanges))
        {
            _pluginWarningNotificationManager.NotifyForMissingPlugins(Pair.UserData, PlayerName!, playerChanges);
        }
    }

    private async Task<bool> CanDownloadAppearanceAsync(DataApplication application, int filterVersion, CancellationToken token)
    {
        bool download = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (Pair.FilterVersion != filterVersion)
            {
                return false;
            }

            CheckHeight(application.ApplicationBase, application.CharacterData);
            application.CheckedBeforeDownload = true;
            await CheckAdaptiveAppearanceAsync(application, filterVersion, token).ConfigureAwait(false);
            download = !application.IsAppearanceFiltered && Pair.FilterVersion == filterVersion && Pair.CanChangeAppearance;

            return download;
        }
        finally
        {
            if (!download)
            {
                _downloadManager.ClearDownload();
            }
        }
    }

    private async Task CheckAdaptiveAppearanceAsync(DataApplication application, int filterVersion, CancellationToken token)
    {
        var applied = !application.ForceApplyCustomization && HasAppliedUnfilteredAppearance ? _appliedData : null;
        var (bytes, additional) = applied?.FileReplacements == application.CharacterData.FileReplacements && !application.UpdateModdedPaths ? (Pair.AppearanceBytes, 0L)
            : await _playerPerformanceService.GetAppearanceSizeAsync(application.CharacterData, applied, ActiveCompressionRedirects, application.CheckedFiles, token,
                application.CheckedBeforeDownload ? _downloadManager : null).ConfigureAwait(false);

        application.CheckedFiles = null;
        token.ThrowIfCancellationRequested();
        if (_disposed || !Pair.CanChangeAppearance || Pair.FilterVersion != filterVersion)
        {
            return;
        }

        Pair.AppearanceBytes = bytes;
        if (_pairDataApplicationManager.CanLoadAdaptiveAppearance(Pair, additional))
        {
            return;
        }

        if (application.LoadMode == AppearanceLoadMode.WithOverrides)
        {
            _performanceConfigurationManager.ChangeOverride(PairOverrideList.PairVisibility, Pair.UserData, add: true, reapply: false);

            return;
        }

        application.FilterAppearance(CharacterDataFilterReason.Adaptive);
    }

    private void CheckHeight(Guid applicationBase, CharacterData characterData)
    {
        if (_playerPerformanceService.CheckForRspHeight(Pair, characterData))
        {
            return;
        }

        Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Cancelled, Pair.PlayerName,
            Pair.UserData, nameof(ApplyCharacterDataAsync), EventSeverity.Warning, $"Pair {Pair.PairUIDName} exceeded height threshold!")));
        ForgetAppearance();

        throw new PairDataApplicationException(PairDataExceptionReason.ThresholdViolation, "Pair violates the height threshold!");
    }

    // This step figures out what mod files we need for the pair and downloads them
    private async Task<Dictionary<(string GamePath, string? Hash), string>?> DownloadAndVerifyCharacterModFilesAsync(DataApplication dataApplication, int filterVersion,
        CancellationToken cancellationToken)
    {
        Logger.LogTrace("[BASE-{appBase}] {method} {pair}", dataApplication.ApplicationBase, nameof(DownloadAndVerifyCharacterModFilesAsync), Pair.PairUIDName);
        cancellationToken.ThrowIfCancellationRequested();

        var applicationBase = dataApplication.ApplicationBase;
        var updatedData = dataApplication.CharacterDataToUpdate;
        var charaData = dataApplication.CharacterData;

        Logger.LogDebug("[BASE-{appbase}] Downloading and applying character for {name}", applicationBase, this);

        if (updatedData.Count == 0 && !dataApplication.CheckThresholds)
        {
            Logger.LogDebug("[BASE-{appBase}] Nothing to update for {obj}", applicationBase, this);

            return null;
        }

        Stopwatch stopwatch;
        Dictionary<(string GamePath, string? Hash), string> moddedPaths = [];
        HashSet<string> locallyPresentFiles;
        List<FileReplacementData> toDownloadReplacements;
        int numberOfFilesToDownload = -1;
        var compressedAlternateUsage = ComputeCompressedAlternateUsage(); // check if we are using comp alts or not for this pair

        //var updateModdedPaths = updatedData.Values.Any(v => v.Any(p => p == PlayerChanges.ModFiles));
        if (dataApplication.UpdateModdedPaths)
        {
            int maxAttempts = 10;
            int attempts = 0;
            ActiveCompressionRedirects.Clear();
            // This part does a ton of lifting, but basically checks for mod files we do not have yet that we will need for this pair
            (toDownloadReplacements, locallyPresentFiles, moddedPaths) = await TryCalculateModdedDictionary(applicationBase, charaData,
                compressedAlternateUsage, ActiveCompressionRedirects, cancellationToken, dataApplication).ConfigureAwait(false);

            Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Downloading, Pair.PlayerName,
                Pair.UserData, nameof(DownloadAndVerifyCharacterModFilesAsync), EventSeverity.Informational,
                $"Starting checks and file downloads for {Pair.PairUIDName}")));

            stopwatch = Stopwatch.StartNew();
            // We go through the download loop up to 10 times in case any of the downloads fail. This is honestly hacky and should be better handled based on failure reason.
            while (toDownloadReplacements.Count > 0 && attempts < maxAttempts && !cancellationToken.IsCancellationRequested)
            {
                attempts++;

                if (_pairDownloadTask != null && !_pairDownloadTask.IsCompleted)
                {
                    Logger.LogDebug("[BASE-{appBase}] Finishing prior running download task for player {pair}", applicationBase, Pair.PairUIDName);
                    await _pairDownloadTask.ConfigureAwait(false);
                }

                Logger.LogDebug("[BASE-{appBase}] Downloading/checking for missing files for player {pair}", applicationBase, Pair.PairUIDName);

                Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Downloading, PlayerName,
                    Pair.UserData, nameof(DownloadAndVerifyCharacterModFilesAsync), EventSeverity.Informational,
                    $"Downloading {toDownloadReplacements.Count} files for {Pair.PairUIDName}")));

                Dictionary<string, string> compressionSubstitutions = new Dictionary<string, string>();
                // This gets a list of file download dtos from the file server that we need for this pair, not the actual files.
                // This contains meta data and download links for each file.
                var toDownloadFiles = await _downloadManager.InitiateDownloadList(_charaHandler!.Name, toDownloadReplacements
                    .Select(f => f.Hash)
                    .Distinct(StringComparer.Ordinal)
                    .ToList(), compressedAlternateUsage, compressionSubstitutions, locallyPresentFiles, 0, cancellationToken).ConfigureAwait(false);
                if (numberOfFilesToDownload < 0)
                {
                    numberOfFilesToDownload = toDownloadFiles.Count;
                }

                foreach (var (source, alternate) in compressionSubstitutions)
                {
                    ActiveCompressionRedirects[source] = alternate;
                }

                // basically check the meta data for each of the files before we even download them to see if it'll exceed thresholds
                var exceededThreshold = await _playerPerformanceService.CheckVramUsageThresholds(Pair, charaData, toDownloadFiles, dataApplication.FilterInsteadOfPausing, cancellationToken).ConfigureAwait(false);
                if (exceededThreshold == null && dataApplication.FilterInsteadOfPausing)
                {
                    exceededThreshold = await _playerPerformanceService.CheckTriangleUsageThresholds(Pair, charaData, filterInsteadOfPausing: true, cancellationToken).ConfigureAwait(false);
                }

                if (exceededThreshold != null && !TryOverrideAppearanceThreshold(dataApplication))
                {
                    _downloadManager.ClearDownload();
                    HandlePerformanceThresholdViolation(dataApplication, exceededThreshold);

                    return null;
                }

                if (attempts == 1 && dataApplication.LoadMode != AppearanceLoadMode.Once && _pairDataApplicationManager.AdaptiveEnabled
                    && !await CanDownloadAppearanceAsync(dataApplication, filterVersion, cancellationToken).ConfigureAwait(false))
                {
                    return null;
                }

                if (attempts == 1 && numberOfFilesToDownload > 0)
                {
                    Pair.PublishEvent(nameof(PairDataApplicationHandler), $"Downloading {numberOfFilesToDownload} {(numberOfFilesToDownload == 1 ? "file" : "files")}.");
                }

                // start download for needed files
                _pairDownloadTask = Task.Run(() => _downloadManager.DownloadFiles(new DownloadBatchInfo(_charaHandler!.Name, "Player", _charaHandler),
                    toDownloadReplacements, compressionSubstitutions, cancellationToken), cancellationToken);

                await _pairDownloadTask.ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();

                // check again if we have files we still need to download, if so, this loop begins again
                (toDownloadReplacements, locallyPresentFiles, moddedPaths) = await TryCalculateModdedDictionary(applicationBase, charaData,
                    compressedAlternateUsage, ActiveCompressionRedirects, cancellationToken).ConfigureAwait(false);

                if (toDownloadReplacements.TrueForAll(c => _downloadManager.ForbiddenTransfers.Exists(f => string.Equals(f.Hash, c.Hash, StringComparison.Ordinal))))
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);

                (toDownloadReplacements, locallyPresentFiles, moddedPaths) = await TryCalculateModdedDictionary(applicationBase, charaData,
                    compressedAlternateUsage, ActiveCompressionRedirects, cancellationToken).ConfigureAwait(false);
            }

            stopwatch.Stop();

            // we do a bunch of rechecks and file validation for stuff to make sure nothing wound up missing

            var hashes = moddedPaths.Keys.Select(key => key.Hash).Where(hash => !string.IsNullOrWhiteSpace(hash)).Select(hash => hash!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var rescan = await _fileDbManager.GetFirstFileCacheEntitiesByHashes(hashes, cancellationToken).ConfigureAwait(false);
            var foundHashes = rescan.Where(entry => entry.Value != null).Select(entry => entry.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missingHashes = hashes.Except(foundHashes, StringComparer.OrdinalIgnoreCase).ToArray();
            var missingMappedPaths = moddedPaths.Where(entry => entry.Key.Hash != null && !File.Exists(entry.Value)).ToArray();
            if (missingHashes.Length > 0 || missingMappedPaths.Length > 0)
            {
                Logger.LogWarning("[BASE-{appBase}] Missing hashes: {hashes}; missing mapped files: {paths}", 
                    applicationBase, string.Join(", ", missingHashes), string.Join(", ", missingMappedPaths.Select(entry => $"{entry.Key.GamePath} [{entry.Key.Hash}] => {entry.Value}")));
            }

            if (toDownloadReplacements.Count > 0)
            {
                int blocked = 0;
                MissingFiles.Clear();

                foreach (var missing in toDownloadReplacements)
                {
                    var sourceHashes = ActiveCompressionRedirects
                        .Where(redirect => string.Equals(redirect.Value, missing.Hash, StringComparison.OrdinalIgnoreCase))
                        .Select(redirect => redirect.Key)
                        .Append(missing.Hash)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    var dtoEntries = charaData.FileReplacements
                        .SelectMany(kind => kind.Value
                        .Where(replacement => sourceHashes.Contains(replacement.Hash))
                        .Select(replacement => $"{kind.Key} [{replacement.Hash}]: {string.Join(", ", replacement.GamePaths)}"))
                        .ToArray();

                    if (MissingFiles.TryAdd(missing.Hash, string.Join(", ", missing.GamePaths))
                        && _downloadManager.ForbiddenTransfers.Exists(f => string.Equals(f.Hash, missing.Hash, StringComparison.OrdinalIgnoreCase)))
                    {
                        blocked++;
                    }

                    Logger.LogWarning("[BASE-{appBase}] Missing files for {pair}: Requested Hash: {hash}, Requested Paths: {paths}, DTO entries: {dtoEntries}",
                        applicationBase, Pair.PairUIDName, missing.Hash, string.Join(", ", missing.GamePaths), string.Join(" | ", dtoEntries));
                }

                Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Failed, Pair.PlayerName, Pair.UserData,
                    nameof(DownloadAndVerifyCharacterModFilesAsync), EventSeverity.Error, $"At least one file failed to download for {Pair.PairUIDName}")));

                int failed = MissingFiles.Count - blocked;
                if (blocked > 0)
                {
                    Pair.PublishEvent(nameof(PairDataApplicationHandler), $"{blocked} {(blocked == 1 ? "file was" : "files were")} blocked by the service and excluded from sync.", EventSeverity.Warning);
                }
                if (failed > 0)
                {
                    Pair.PublishEvent(nameof(PairDataApplicationHandler), $"{failed} {(failed == 1 ? "file" : "files")} could not be downloaded. Appearance may be incomplete.", EventSeverity.Warning);
                }

                dataApplication.FilesExcluded = true;
            }
            else if (missingHashes.Length > 0 || missingMappedPaths.Length > 0)
            {
                Pair.PublishEvent(nameof(PairDataApplicationHandler), "Some required files are missing. Appearance may be incomplete.", EventSeverity.Warning);
                dataApplication.FilesExcluded = true;
            }
            else if (numberOfFilesToDownload > 0)
            {
                Pair.PublishEvent(nameof(PairDataApplicationHandler), $"Successfully downloaded {numberOfFilesToDownload} {(numberOfFilesToDownload == 1 ? "file" : "files")}.");
            }
            else if (hashes.Count > 0)
            {
                Pair.PublishEvent(nameof(PairDataApplicationHandler), "All required files are already available locally.");
            }

            if (numberOfFilesToDownload > 0)
            {
                Logger.LogDebug("[BASE-{appBase}] Downloaded {count} file(s) in {attempts} total attempt(s) for {player}:{uid} in {elapsedMs}ms",
                applicationBase, numberOfFilesToDownload, attempts, PlayerName, Pair.UserData.UID, stopwatch.ElapsedMilliseconds);
            }
        }

        if (dataApplication.UpdateModdedPaths || dataApplication.CheckThresholds)
        {
            var exceededThreshold = await _playerPerformanceService.CheckBothThresholds(Pair, charaData, dataApplication.FilterInsteadOfPausing, cancellationToken).ConfigureAwait(false);
            if (exceededThreshold != null && !TryOverrideAppearanceThreshold(dataApplication))
            {
                HandlePerformanceThresholdViolation(dataApplication, exceededThreshold);

                return null;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Downloading, Pair.PlayerName,
            Pair.UserData, nameof(DownloadAndVerifyCharacterModFilesAsync), EventSeverity.Informational,
            $"Finished file checks and downloads for {Pair.PairUIDName}")));

        if (_pairDataApplicationManager.UseAdaptiveTriangles && Pair.AppearanceTriangles < 0 && dataApplication.UpdateModdedPaths && !_pairDataApplicationManager.HasNewerFullUpdate(Pair, dataApplication.Sequence))
        {
            Pair.AppearanceTriangles = _playerPerformanceService.GetCachedTriangles(charaData);
        }

        return updatedData.Count == 0 ? null : moddedPaths;
    }

    private bool TryOverrideAppearanceThreshold(DataApplication dataApplication)
    {
        if (dataApplication.LoadMode == AppearanceLoadMode.Normal || !dataApplication.FilterInsteadOfPausing)
        {
            return false;
        }

        if (dataApplication.LoadMode == AppearanceLoadMode.WithOverrides)
        {
            _performanceConfigurationManager.ChangeOverride(PairOverrideList.AutoThresholdPausing, Pair.UserData, add: true, reapply: false);
        }

        return true;
    }

    private void HandlePerformanceThresholdViolation(DataApplication dataApplication, string exceededThreshold)
    {
        if (dataApplication.FilterInsteadOfPausing)
        {
            dataApplication.FilterAppearance(CharacterDataFilterReason.Threshold);
            dataApplication.ExceededThreshold = exceededThreshold;

            return;
        }

        Mediator.Publish(new EventMessage(new DataApplicationEvent(dataApplication.ApplicationBase, DataApplicationStatus.Cancelled,
            Pair.PlayerName, Pair.UserData, nameof(DownloadAndVerifyCharacterModFilesAsync), EventSeverity.Warning,
            $"Pair {Pair.PairUIDName} exceeded performance thresholds.")));

        ForgetAppearance();

        throw new PairDataApplicationException(PairDataExceptionReason.ThresholdViolation, "Pair violates the VRAM/triangle threshold.");
    }

    private static readonly string[] ExpansionNames = [
        "A Realm Reborn",
        "Heavensward",
        "Stormblood",
        "Shadowbringers",
        "Endwalker",
        "Dawntrail",
        "Evercold",
    ];

    private async Task ValidateCharacterModFilesAsync(DataApplication dataApplication, Dictionary<(string GamePath, string? Hash), string> moddedPaths, CancellationToken cancellationToken)
    {
        Logger.LogTrace("[BASE-{appBase}] {method} {pair}", dataApplication.ApplicationBase, nameof(ValidateCharacterModFilesAsync), Pair.PairUIDName);
        var applicationBase = dataApplication.ApplicationBase;
        var charaData = dataApplication.CharacterData;

        var startTime = Stopwatch.GetTimestamp();

        // Proactively check the incoming files for specific known sources of crashes
        if (_configService.Current.EnableValidationChecks)
        {
            Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Applying, Pair.PlayerName,
                Pair.UserData, nameof(ApplyDataApplicationAsync), EventSeverity.Informational,
                $"Performing file validation checks for {Pair.PairUIDName}")));

            var replacementPaths = charaData.FileReplacements.Values
                .SelectMany(value => value)
                .SelectMany(replacement => replacement.GamePaths)
                .ToHashSet(StringComparer.Ordinal);
            HashSet<string>? unsafeFiles = null;
            HashSet<string>? missingExpansionFiles = null;
            foreach (var file in moddedPaths.ToArray()) // .ToArray() so we can modify the dictionary as we loop through it
            {
                if (file.Key.Hash == null)
                {
                    // Validate vanilla redirection
                    int expansionId = ValidationUtils.ParseExpansionId(file.Value);
                    if (!_dalamudUtil.IsExpansionInstalled(expansionId))
                    {
                        _filesThatHaveBeenVerifiedBad.TryAdd(file.Value, 0);
                        string expansionName = expansionId < ExpansionNames.Length ? ExpansionNames[expansionId] : expansionId.ToString();
                        Logger.LogWarning("{uid} ({name}): File {dest} to be used as {source} is from the {expansionName} expansion which is not installed.",
                            Pair.UserData.UID, PlayerName, file.Value, file.Key.GamePath, expansionName);
                        (missingExpansionFiles ??= new(StringComparer.OrdinalIgnoreCase)).Add(file.Value);
                        moddedPaths.Remove(file.Key);
                    }
                }
                else
                {
                    // Validate modded file
                    var extension = Path.GetExtension(file.Key.GamePath);
                    if (_filesThatHaveBeenVerifiedBad.ContainsKey(file.Key.Hash))
                    {
                        Logger.LogWarning("{uid} ({name}): File {hash} to be used as {gamePath} looks like it could crash game and will be ignored.",
                            Pair.UserData.UID, PlayerName, file.Key.Hash, file.Key.GamePath);
                        (unsafeFiles ??= new(StringComparer.OrdinalIgnoreCase)).Add(file.Key.Hash);
                        moddedPaths.Remove(file.Key);

                        continue;
                    }
                    if (!FileExtensionsToValidate.Contains(extension, StringComparer.OrdinalIgnoreCase) || _filesThatHaveBeenVerifiedGood.ContainsKey(file.Key.Hash))
                    {
                        continue;
                    }

                    var filePath = file.Value;
                    if (filePath != null)
                    {
                        try
                        {
                            var bytes = await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
                            var validationMessages = FileValidation.ValidateFile(_dataManager.Excel, _dalamudUtil.InstalledExpansions, bytes, extension, path => path.Contains('/')
                                && (_dataManager.FileExists(path) || replacementPaths.Contains(path))).ToArray();

                            if (validationMessages.Length > 0)
                            {
                                var messageString = string.Join(", ", validationMessages.Select(message => $"[{message.ID}]: {message.Title} ({message.Level})"));

                                if (validationMessages.Any(message => message.Level == MessageLevel.Crash))
                                {
                                    _filesThatHaveBeenVerifiedBad.TryAdd(file.Key.Hash, 0);
                                    Logger.LogWarning("{uid} ({name}): File {hash} to be used as {gamePath} looks like it could crash game and will be ignored. \n  {description}",
                                        Pair.UserData.UID, PlayerName, file.Key.Hash, file.Key.GamePath, messageString);
                                    (unsafeFiles ??= new(StringComparer.OrdinalIgnoreCase)).Add(file.Key.Hash);
                                    moddedPaths.Remove(file.Key);

                                    continue;
                                }
                                else
                                {
                                    _filesThatHaveBeenVerifiedGood.TryAdd(file.Key.Hash, 0);
                                    Logger.LogDebug("{uid} ({name}): File {hash} to be used as {gamePath} looks like it might have some mistakes, but will still be used. \n  {description}",
                                        Pair.UserData.UID, PlayerName, file.Key.Hash, file.Key.GamePath, messageString);
                                }
                            }

                            _filesThatHaveBeenVerifiedGood.TryAdd(file.Key.Hash, 0);
                        }
                        catch (IOException ex)
                        {
                            Logger.LogWarning(ex, "Couldn't read downloaded file {filePath} for validation!", filePath);
                        }
                    }
                }
            }

            if (unsafeFiles != null)
            {
                dataApplication.FilesExcluded = true;
                Pair.PublishEvent(nameof(PairDataApplicationHandler),
                    $"{unsafeFiles.Count} potentially unsafe {(unsafeFiles.Count == 1 ? "file was" : "files were")} excluded to prevent a game crash.", EventSeverity.Warning);
            }
            if (missingExpansionFiles != null)
            {
                dataApplication.FilesExcluded = true;
                Pair.PublishEvent(nameof(PairDataApplicationHandler),
                    $"{missingExpansionFiles.Count} {(missingExpansionFiles.Count == 1 ? "file requires" : "files require")} an expansion you do not have installed.", EventSeverity.Warning);
            }
        }

        var totalTime = Stopwatch.GetElapsedTime(startTime).TotalMilliseconds;
        Logger.LogDebug("[BASE-{appBase}] Mod validation for {pair} took {totalTime:F3}ms", applicationBase, Pair.PairUIDName, totalTime);
    }

    private async Task ApplyDataApplicationAsync(DataApplication dataApplication, Dictionary<(string GamePath, string? Hash), string> moddedPaths,
        CancellationToken cancellationToken)
    {
        Logger.LogTrace("[BASE-{appBase}] {method} {pair}", dataApplication.ApplicationBase, nameof(ApplyDataApplicationAsync), Pair.PairUIDName);
        var applicationId = Guid.NewGuid();
        var applicationBase = dataApplication.ApplicationBase;
        var charaData = dataApplication.CharacterData;
        var updatedData = dataApplication.CharacterDataToUpdate;

        if (_penumbraCollection == null)
        {
            Logger.LogError("No penumbra collection exists for {pair}!", Pair.PlayerName);

            Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Failed, Pair.PlayerName,
                Pair.UserData, nameof(ApplyDataApplicationAsync), EventSeverity.Error,
                $"No Penumbra collection exists for {Pair.PairUIDName}")));

            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, "Pair does not have a valid Penumbra collection applied.");
        }

        try
        {
            Logger.LogDebug("[BASE-{applicationId}] Starting application task for {this}: {appId}", applicationBase, this, applicationId);
            Logger.LogDebug("[{applicationId}] Waiting for initial draw for for {handler}", applicationId, _charaHandler);
            var drawResult = await _dalamudUtil.WaitWhileCharacterIsDrawing(Logger, _charaHandler!, applicationId, 10000, cancellationToken).ConfigureAwait(false);
            if (drawResult != DrawWaitResult.Ready)
            {
                throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState,
                    $"Character data application deferred because the player draw wait ended with {drawResult}");
            }

            cancellationToken.ThrowIfCancellationRequested();

            // A completed framework draw check can resume here inline
            if (_dalamudUtil.IsOnFrameworkThread)
            {
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                cancellationToken.ThrowIfCancellationRequested();
            }

            var moddedPathsData = _registeredPaths;
            if (dataApplication.UpdateModdedPaths)
            {
                moddedPathsData = new(moddedPaths.Count, StringComparer.OrdinalIgnoreCase);
                HashSet<string>? duplicates = null;
                List<string>? effects = null;
                foreach (var (key, target) in moddedPaths)
                {
                    if (!moddedPathsData.TryAdd(key.GamePath, target))
                    {
                        (duplicates ??= new(StringComparer.OrdinalIgnoreCase)).Add(key.GamePath);
                    }
                    else if (key.GamePath.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase))
                    {
                        effects ??= [];
                        effects.Add(key.GamePath);
                    }
                }

                if (duplicates != null)
                {
                    foreach (var group in moddedPaths.Where(entry => duplicates.Contains(entry.Key.GamePath)).GroupBy(entry => entry.Key.GamePath, StringComparer.OrdinalIgnoreCase))
                    {
                        moddedPathsData[group.Key] = group.OrderByDescending(entry => entry.Key.Hash == null).ThenBy(entry => entry.Key.Hash, StringComparer.Ordinal).First().Value;
                        Logger.LogWarning("[BASE-{applicationId}] {pair} Multiple replacements target {gamePath}: {replacements}", applicationBase,
                            Pair.PairUIDName, group.Key, string.Join(", ", group.Select(entry => $"Hash: {entry.Key.Hash ?? "SWAP"}, Path:{entry.Value}")));
                    }
                }

                dataApplication.VfxFiles = effects?.Select(path => moddedPathsData[path].Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);

                // The collection is shared so we need to resolve the affected kinds before going back to the framework
                if (moddedPathsData.Count > 0)
                {
                    dataApplication.ModdedKinds = charaData.FileReplacements
                        .Where(entry => entry.Value.SelectMany(file => file.GamePaths).Any(moddedPathsData.ContainsKey))
                        .Select(entry => entry.Key).ToArray();
                }

                Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Applying, Pair.PlayerName,
                    Pair.UserData, nameof(ApplyDataApplicationAsync), EventSeverity.Informational, $"Applying Penumbra updates for {Pair.PairUIDName}")));
            }

            var metadata = dataApplication.UpdateManip ? PenumbraMetadata.NormalizeEmpty(charaData.ManipulationData) : _registeredMetadata;
            dataApplication.Resources = _ipcManager.Tweaks.Resources;
            dataApplication.Check = PrepareAppearanceCheck(dataApplication, moddedPathsData, metadata, _penumbraCollection.Value);

            // This runs against each object kind, player, pet, etc. and applies the changes
            bool penumbraApplied = false;
            foreach (var kind in updatedData)
            {
                Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Applying, Pair.PlayerName, 
                    Pair.UserData, nameof(ApplyDataApplicationAsync), EventSeverity.Informational, $"Applying character data of type {kind.Key} for {Pair.PairUIDName}")));

                penumbraApplied = await ApplyCustomizationDataAsync(dataApplication, kind.Key, moddedPathsData, metadata, penumbraApplied, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (dataApplication.IncrementalPlayer && !dataApplication.IsAppearanceFiltered && updatedData.ContainsKey(ObjectKind.Player))
            {
                _pendingAppearanceCheck = dataApplication.Check;
            }

            if (dataApplication.UpdateModdedPaths)
            {
                long appliedDataBytes = await Task.Run(() =>
                {
                    long totalBytes = -1;
                    foreach (var path in moddedPathsData.Values.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var file = new FileInfo(path);
                        if (file.Exists)
                        {
                            totalBytes = Math.Max(0, totalBytes) + file.Length;
                        }
                    }

                    return totalBytes;
                }, cancellationToken).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();
                LastAppliedDataBytes = appliedDataBytes;
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidDataException ex)
        {
            _forceApplyMods = true;
            Logger.LogDebug(ex, "[{applicationId}] Player became invalid during application", applicationId);

            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState,
                "Character data application deferred because the player became invalid during application.");
        }
        catch (AggregateException ex) when (ex.InnerExceptions.Any(e => e is NullReferenceException or ArgumentNullException or InvalidDataException))
        {
            _forceApplyMods = true;
            Logger.LogDebug("[{applicationId}] Cancelled, player turned null during application", applicationId);
            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState,
                "Character data application deferred because the player became invalid during application.");
        }
        catch (PairDataApplicationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[{applicationId}] Cancelled", applicationId);
            throw;
        }

        Logger.LogDebug("[{applicationId}] Application finished", applicationId);

        Mediator.Publish(new EventMessage(new DataApplicationEvent(applicationBase, DataApplicationStatus.Completed, Pair.PlayerName,
                Pair.UserData, nameof(ApplyDataApplicationAsync), EventSeverity.Informational,
                $"Data application finished for {Pair.PairUIDName}")));
    }

    private async Task<bool> ApplyCustomizationDataAsync(DataApplication dataApplication, ObjectKind objectKind, Dictionary<string, string> moddedPathsData, string metadata, bool penumbraApplied, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var applicationId = dataApplication.ApplicationBase;
        var charaData = dataApplication.CharacterData;
        var characterChanges = dataApplication.CharacterDataToUpdate[objectKind];

        if (_charaHandler == null)
        {
            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, "Character data application deferred because the player became unavailable");
        }

        string? handlerInfo = await WaitForCharacterToDrawAsync(applicationId, objectKind, cancellationToken).ConfigureAwait(false);
        if (handlerInfo == null)
        {
            return penumbraApplied;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var orderedCharacterChanges = characterChanges.OrderBy(change => (int)change).ToArray();
        string? glamourerData = null;
        if (characterChanges.Contains(PlayerChanges.Glamourer))
        {
            charaData.GlamourerData.TryGetValue(objectKind, out glamourerData);
        }

        string? decodedScale = null;
        if (characterChanges.Contains(PlayerChanges.Customize) && charaData.CustomizePlusData.TryGetValue(objectKind, out var encodedScale))
        {
            decodedScale = Encoding.UTF8.GetString(Convert.FromBase64String(encodedScale));
        }

        string honorificData = string.Empty;
        if (characterChanges.Contains(PlayerChanges.Honorific) && !string.IsNullOrEmpty(charaData.HonorificData))
        {
            honorificData = Encoding.UTF8.GetString(Convert.FromBase64String(charaData.HonorificData));
        }

        string lociData = characterChanges.Contains(PlayerChanges.Loci) ? charaData.LociData.GetValueOrDefault(objectKind, string.Empty) : string.Empty;

        var timings = _frameworkTimings[objectKind];
        foreach (var change in timings.Keys)
        {
            timings[change] = 0d;
        }

        PlayerChanges? lastFinishedUpdate = null;

        // yes I know _frameworkTimings exists, it was added after this and I was lazy to clean it all up
        double penumbraAssignTempTime = 0;
        double penumbraSetTempTime = 0;
        double customizeSetTime = 0;
        double customizeRevertTime = 0;
        double heelsTime = 0;
        double honorificTime = 0;
        double glamourerTime = 0;
        double moodlesTime = 0;
        double lociRegisterTime = 0;
        double lociSetTime = 0;
        double petNamesTime = 0;
        double redrawTime = 0;

        // 3 groups within one framework call: Glamourer -> Everything else -> Redraw
        var changeGroup = new[]
        {
            orderedCharacterChanges.Where(change => change == PlayerChanges.Glamourer).ToArray(),
            orderedCharacterChanges.Where(change => change != PlayerChanges.Glamourer && change != PlayerChanges.ForcedRedraw).ToArray(),
            orderedCharacterChanges.Where(change => change == PlayerChanges.ForcedRedraw).Take(1).ToArray(), // hash set so this should only ever be one, but just in case someone changes it
        };

        var penumbraCollection = _penumbraCollection!.Value;
        var updateModdedPaths = dataApplication.UpdateModdedPaths;
        var updateManip = dataApplication.UpdateManip;

        if (Logger.IsEnabled(LogLevel.Trace)) // Avoid joining the ordered character changes
        {
            Logger.LogTrace("[REDRAW] receiver plan app: {app} uid: {uid} kind: {kind} collection: {collection} files: {files} metadata: {meta} filters: {filters} changes: {changes}",
                applicationId, Pair.UserData.UID, objectKind, penumbraCollection, updateModdedPaths, updateManip, dataApplication.FilterReasons, string.Join(", ", orderedCharacterChanges));
        }

        Interlocked.Increment(ref _pendingDataIpcCounts);
        Logger.LogTrace("Number of pending data applications via IPCs: {count}", Volatile.Read(ref _pendingDataIpcCounts));
        try
        {
            var contentId = Pair.ContendId;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (attempt > 0)
                {
                    // glamourer holds a temporary lock until the game starts rebuilding the actor
                    var draw = await _dalamudUtil.RunAfterFrameworkTicks(() => _dalamudUtil.WaitWhileCharacterIsDrawing(Logger, contentId, objectKind, applicationId, 10000, cancellationToken),
                        1, cancellationToken).Unwrap().ConfigureAwait(false);
                    if (draw != DrawWaitResult.Ready)
                    {
                        throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, $"Glamourer draw wait ended with {draw}");
                    }
                }

                bool waitForGlamourer = false;
                bool nonPlayerObjectAndNull = false;
                string? failureReason = null;
                PlayerChanges? failedChange = null;

                bool ApplyOnFramework()
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (attempt > 0 && (Pair.ContendId != contentId || _penumbraCollection != penumbraCollection || _dalamudUtil.IsZoning
                        || _dalamudUtil.IsInGpose || _dalamudUtil.IsInCutscene || _dalamudUtil.IsOccupiedInCutSceneEvent))
                    {
                        throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, "Pair appearance changed during Glamourer retry.");
                    }

                    foreach (var changes in changeGroup)
                    {
                        if (changes.Length == 0)
                        {
                            continue;
                        }

                        bool groupValid = _dalamudUtil.TryActOnFramework(contentId,
                            (player, playerAddress) =>
                            {
                                nint characterAddress = _dalamudUtil.GetObjectAddressByObjectKindAndAddress(objectKind, playerAddress);
                                var chara = _dalamudUtil.GetCharacterFromObjectTableByAddressWhenAlreadyOnFrameworkThread(characterAddress);
                                if (chara == null)
                                {
                                    if (objectKind != ObjectKind.Player)
                                    {
                                        nonPlayerObjectAndNull = true;
                                        return;
                                    }

                                    throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, "Character data application deferred because the player became unavailable");
                                }

                                if (!_pairDataApplicationManager.TryRevertPendingPairOnFramework(contentId, out waitForGlamourer, objectKind))
                                {
                                    throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, "Previous pair appearance cleanup is still pending!");
                                }

                                if (waitForGlamourer)
                                {
                                    return;
                                }

                                if (objectKind != ObjectKind.Player)
                                {
                                    var identity = (characterAddress, chara.GameObjectId, chara.BaseId);
                                    if (_companions.TryGetValue(objectKind, out var previous) && previous != identity)
                                    {
                                        _appliedChanges.RemoveWhere(entry => entry.Kind == objectKind && entry.Change != PlayerChanges.ModFiles);
                                    }
                                    _companions[objectKind] = identity;
                                }

                                var playerIndex = player.ObjectIndex;
                                var characterIndex = chara.ObjectIndex;

                                if (!penumbraApplied && (updateModdedPaths || updateManip))
                                {
                                    _registrationUncommitted = true;
                                    if (!IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.Penumbra.UsesCollectionOnFramework(playerIndex, penumbraCollection)
                                            || _ipcManager.Penumbra.AssignTemporaryCollectionOnFramework(penumbraCollection, playerIndex), out penumbraAssignTempTime))
                                    {
                                        throw new PairDataApplicationException(PairDataExceptionReason.IpcInvocationError, "Could not assign the pair's Penumbra collection.");
                                    }

                                    if (dataApplication.Check is { } check)
                                    {
                                        check.RedrawCount = check.Handler.RedrawCount;
                                    }

                                    bool registered = IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.Penumbra.SetPairAppearanceOnFramework(applicationId, penumbraCollection,
                                        Pair.UserData.UID, moddedPathsData, metadata, _registeredMetadata.Length != 0 && metadata.Length == 0), out penumbraSetTempTime);
                                    if (!registered)
                                    {
                                        throw new PairDataApplicationException(PairDataExceptionReason.IpcInvocationError, "Could not register the pair's Penumbra appearance.");
                                    }

                                    if (updateModdedPaths)
                                    {
                                        // Clearing a mapping can leave the previous resources drawn until redraw succeeds
                                        foreach (var (kind, _) in _appliedChanges.Where(entry => entry.Change == PlayerChanges.ModFiles).ToArray())
                                        {
                                            _appliedChanges.Remove((kind, PlayerChanges.ModFiles));
                                            if (!dataApplication.ModdedKinds.Contains(kind))
                                            {
                                                _appliedChanges.Add((kind, PlayerChanges.ForcedRedraw));
                                            }
                                        }
                                        foreach (var kind in dataApplication.ModdedKinds)
                                        {
                                            _appliedChanges.Add((kind, PlayerChanges.ModFiles));
                                            if (kind == ObjectKind.Player || _companions.ContainsKey(kind))
                                            {
                                                continue;
                                            }

                                            var address = _dalamudUtil.GetObjectAddressByObjectKindAndAddress(kind, playerAddress);
                                            if (_dalamudUtil.GetCharacterFromObjectTableByAddressWhenAlreadyOnFrameworkThread(address) is { } actor)
                                            {
                                                _companions[kind] = (address, actor.GameObjectId, actor.BaseId);
                                            }
                                        }

                                        _registeredVfxFiles = dataApplication.VfxFiles;
                                    }

                                    if (_registeredMetadata.Length != 0 && metadata.Length == 0)
                                    {
                                        _appliedChanges.Add((ObjectKind.Player, PlayerChanges.ForcedRedraw));
                                    }

                                    _registeredPaths = moddedPathsData;
                                    _registeredMetadata = metadata;
                                    if (!ApplyResources(dataApplication, playerIndex, playerAddress, player.GameObjectId))
                                    {
                                        changeGroup[^1] = [PlayerChanges.ForcedRedraw];
                                    }

                                    _frameworkTimings[objectKind][updateModdedPaths ? PlayerChanges.ModFiles : PlayerChanges.ModManip] = penumbraAssignTempTime + penumbraSetTempTime;
                                    penumbraApplied = true;
                                }

                                foreach (var change in changes)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    Logger.LogTrace("[REDRAW] execute app: {app} uid: {uid} index: {index} actor: {actor:X} kind: {kind} change: {change}",
                                        applicationId, Pair.UserData.UID, characterIndex, characterAddress, objectKind, change);
                                    switch (change)
                                    {
                                        case PlayerChanges.Glamourer:
                                            bool isPlayer = objectKind == ObjectKind.Player;
                                            bool filterGlamourer = dataApplication.Filter.ExcludedFor(objectKind).HasFlag(CharacterDataParts.Glamourer);
                                            if (isPlayer && filterGlamourer)
                                            {
                                                _keepVanillaAppearance = true;
                                                IIpcCaller.GetIPCTimeToCompletion(() => UpdateVanillaAppearanceOnFramework(characterIndex, applicationId), out glamourerTime);
                                            }
                                            else
                                            {
                                                bool wasKeepingVanilla = isPlayer && _keepVanillaAppearance;
                                                bool applied = !string.IsNullOrEmpty(glamourerData) && IIpcCaller.GetIPCTimeToCompletion(
                                                    () => _ipcManager.Glamourer.ApplyAllOnFramework(characterIndex, glamourerData, applicationId, out waitForGlamourer), out glamourerTime);
                                                if (waitForGlamourer)
                                                {
                                                    return;
                                                }

                                                if (applied)
                                                {
                                                    _appliedChanges.Add((objectKind, change));
                                                }

                                                if (isPlayer && applied && dataApplication.Check is { } appearance)
                                                {
                                                    appearance.EquipmentApplied = true;
                                                }

                                                if (!applied && (filterGlamourer || wasKeepingVanilla) && _appliedChanges.Contains((objectKind, change)))
                                                {
                                                    if (IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.Glamourer.TryRevertOnFramework(Logger, applicationId, characterAddress), out var revertTime))
                                                    {
                                                        _appliedChanges.Remove((objectKind, change));
                                                    }
                                                    glamourerTime += revertTime;
                                                }

                                                if (wasKeepingVanilla)
                                                {
                                                    _keepVanillaAppearance = false;
                                                }
                                            }

                                            _frameworkTimings[objectKind][change] = glamourerTime;
                                            break;

                                        case PlayerChanges.Customize:
                                            if (!string.IsNullOrEmpty(decodedScale))
                                            {
                                                var profile = IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.CustomizePlus.SetBodyScaleOnFramework(characterIndex, decodedScale), out customizeSetTime);
                                                if (profile.HasValue && profile != Guid.Empty)
                                                {
                                                    _customizeIds[objectKind] = profile;
                                                }
                                            }
                                            else if (_customizeIds.TryGetValue(objectKind, out var customizeId) && IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.CustomizePlus.RevertByIdFromFramework(customizeId), out customizeRevertTime))
                                            {
                                                _customizeIds.Remove(objectKind);
                                            }
                                            _frameworkTimings[objectKind][change] = customizeRevertTime + customizeSetTime;
                                            break;

                                        case PlayerChanges.Heels:
                                            if (dataApplication.Filter.ExcludedFor(objectKind).HasFlag(CharacterDataParts.Heels))
                                            {
                                                if (_appliedChanges.Contains((objectKind, change)) && IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.Heels.RestoreOffsetForPlayerFromFramework(playerAddress), out heelsTime))
                                                {
                                                    _appliedChanges.Remove((objectKind, change));
                                                }
                                            }
                                            else
                                            {
                                                IIpcCaller.GetIPCTimeToCompletion(() => ApplyPlayerAddonOnFramework(change, playerIndex, playerAddress, charaData.HeelsData), out heelsTime);
                                            }
                                            _frameworkTimings[objectKind][change] = heelsTime;
                                            break;

                                        case PlayerChanges.Honorific:
                                            IIpcCaller.GetIPCTimeToCompletion(() => ApplyPlayerAddonOnFramework(change, playerIndex, playerAddress, honorificData), out honorificTime);
                                            _frameworkTimings[objectKind][change] = honorificTime;
                                            break;

                                        case PlayerChanges.Moodles:
                                            IIpcCaller.GetIPCTimeToCompletion(() => ApplyPlayerAddonOnFramework(change, playerIndex, playerAddress, charaData.MoodlesData), out moodlesTime);
                                            _frameworkTimings[objectKind][change] = moodlesTime;

                                            break;

                                        case PlayerChanges.Loci:
                                            if (dataApplication.Filter.ExcludedFor(objectKind).HasFlag(CharacterDataParts.Loci))
                                            {
                                                if (_appliedChanges.Contains((objectKind, change))
                                                    && IIpcCaller.GetIPCTimeToCompletion(() => UnregisterLociOnFramework(objectKind, characterAddress), out lociSetTime))
                                                {
                                                    _appliedChanges.Remove((objectKind, change));
                                                }
                                            }
                                            else if (_appliedChanges.Contains((objectKind, change)) || IIpcCaller.GetIPCTimeToCompletion(() => RegisterLociOnFramework(objectKind, characterAddress), out lociRegisterTime))
                                            {
                                                IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.Loci.SetActorManagerOnFramework(characterAddress, lociData), out lociSetTime);
                                            }
                                            _frameworkTimings[objectKind][change] = lociRegisterTime + lociSetTime;
                                            break;

                                        case PlayerChanges.PetNames:
                                            IIpcCaller.GetIPCTimeToCompletion(() => ApplyPlayerAddonOnFramework(change, playerIndex, playerAddress, charaData.PetNamesData), out petNamesTime);
                                            _frameworkTimings[objectKind][change] = petNamesTime;
                                            break;

                                        case PlayerChanges.ForcedRedraw:
                                            if (objectKind == ObjectKind.Player)
                                            {
                                                _pendingAppearanceCheck = null;
                                                _charaHandler.IsRedrawingViaIpcRequest = true;
                                            }
                                            var redrawRequested = IIpcCaller.GetIPCTimeToCompletion(() => _ipcManager.Penumbra.RedrawOnFramework(Logger, applicationId, characterAddress), out redrawTime);
                                            if (!redrawRequested && objectKind == ObjectKind.Player)
                                            {
                                                _charaHandler.IsRedrawingViaIpcRequest = false;

                                                throw new PairDataApplicationException(PairDataExceptionReason.IpcInvocationError, "Penumbra redraw request failed");
                                            }
                                            _appliedChanges.Remove((objectKind, PlayerChanges.ForcedRedraw));
                                            Pair.LastLoadedSoundSinceRedrawTime = null;
                                            Pair.LastLoadedVFXSinceRedrawTime = null;
                                            _frameworkTimings[objectKind][change] = redrawTime;
                                            break;
                                    }

                                    lastFinishedUpdate = change;
                                }
                            },
                            out var actionFailureReason);

                        if (!groupValid || waitForGlamourer)
                        {
                            failureReason = actionFailureReason;
                            failedChange = changes[0];

                            return false;
                        }
                        if (nonPlayerObjectAndNull)
                        {
                            return true;
                        }
                    }

                    return true;
                }

                await _dataApplicationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    bool playerIsStillValid = await _dalamudUtil.RunOnFrameworkThread(ApplyOnFramework, cancellationToken).ConfigureAwait(false);
                    if (waitForGlamourer)
                    {
                        continue;
                    }

                    if (!playerIsStillValid)
                    {
                        Logger.LogWarning("[{applicationId}] Data application failed for {ident}/{objectKind}. Failed change: {failedChange} last completed change: {lastCompletedChange} reason: {failureReason}",
                            applicationId, Pair.HashedCID, objectKind, failedChange, lastFinishedUpdate, failureReason);

                        throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState,"Character data application deferred because the player changed or became unavailable.");
                    }
                    if (nonPlayerObjectAndNull)
                    {
                        return penumbraApplied;
                    }

                    // we can't simply wait for the IsRedrawingViaIpcRequest to turn false because the character could become invalid
                    if (objectKind == ObjectKind.Player && lastFinishedUpdate == PlayerChanges.ForcedRedraw)
                    {
                        try
                        {
                            // so we need to wait for it properly
                            await WaitForCharacterToDrawAsync(applicationId, objectKind, cancellationToken, _charaHandler).ConfigureAwait(false);
                        }
                        finally
                        {
                            _charaHandler.IsRedrawingViaIpcRequest = false;
                        }
                    }

                    return penumbraApplied;
                }
                finally
                {
                    _dataApplicationGate.Release();
                }
            }

            throw new InvalidOperationException("Glamourer is still locked after retrying the appearance update.");
        }
        finally
        {
            Interlocked.Decrement(ref _pendingDataIpcCounts);
            Logger.LogTrace("Number of pending data applications via IPCs: {count}", Volatile.Read(ref _pendingDataIpcCounts));

            double totalIpcTime = customizeSetTime + customizeRevertTime + heelsTime + honorificTime + glamourerTime + moodlesTime + lociRegisterTime + lociSetTime + petNamesTime + redrawTime +
                penumbraAssignTempTime + penumbraSetTempTime;

            double penumbraMods = penumbraAssignTempTime + penumbraSetTempTime;
            double otherMods = customizeSetTime + customizeRevertTime + heelsTime + honorificTime +
                glamourerTime + moodlesTime + lociRegisterTime + lociSetTime + petNamesTime;

            if (totalIpcTime > 20d)
            {
                Logger.LogWarning("[{applicationId}] Total Data Application for {pair} took {time:F3}ms Penumbra manip: {manip:F3}ms other mods: {mods:F3}ms", 
                    applicationId, Pair.PairUIDName, totalIpcTime, penumbraMods, otherMods);
            }
            else
            {
                if (penumbraMods > 20d)
                {
                    Logger.LogWarning("[{applicationId}] Data Application for {pair} of Penumbra manip took {time:F3}ms", applicationId, Pair.PairUIDName, penumbraMods);
                }

                if (otherMods > 20d)
                {
                    Logger.LogWarning("[{applicationId}] Data Application for {pair} of mod data took {time:F3}ms", applicationId, Pair.PairUIDName, otherMods);
                }
            }

            Logger.LogTrace("[{applicationId}] Framework IPC times for {player} {objectKind}: PenumbraAssignTemp {PenumbraAssignTemp:F3}ms PenumbraSetTemp {PenumbraSetTemp:F3}ms"
                + " CustomizeSet {CustomizeSetMs:F3}ms CustomizeRevert {CustomizeRevertMs:F3}ms Heels {HeelsMs:F3}ms Honorific {HonorificMs:F3}ms"
                + " Glamourer {GlamourerMs:F3}ms Moodles {MoodlesMs:F3}ms LociRegister {LociRegisterMs:F3}ms LociSet {LociSetMs:F3}ms PetNames {PetNamesMs:F3}ms"
                + " Redraw {RedrawMs:F3}ms Total framework time: {TotalMs:F3}ms",
                applicationId, Pair.PairUIDName, objectKind, penumbraAssignTempTime, penumbraSetTempTime, customizeSetTime, customizeRevertTime, heelsTime, honorificTime,
                glamourerTime, moodlesTime, lociRegisterTime, lociSetTime, petNamesTime, redrawTime, totalIpcTime);
        }
    }

    private async Task<string?> WaitForCharacterToDrawAsync(Guid applicationId, ObjectKind objectKind, CancellationToken linkedToken, GameObjectHandler? charaHandler = null)
    {
        linkedToken.ThrowIfCancellationRequested();

        if (_charaHandler == null)
        {
            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, "Character data application deferred because the player became unavailable");
        }

        var result = await _dalamudUtil.WaitWhileCharacterIsDrawing(Logger, Pair.ContendId, objectKind, applicationId, 10000, linkedToken, charaHandler).ConfigureAwait(false);
        if (result == DrawWaitResult.Missing)
        {
            if (objectKind != ObjectKind.Player)
            {
                return null;
            }
            throw new PairDataApplicationException(PairDataExceptionReason.InvalidCharacterState, $"Draw wait for {objectKind} ended with {result}");
        }
        // I wanted to do DrawWaitResult.Ready above but you just have to sit and wait forever or just move on because loading with a ton of playes and the games culling
        // can cause some wicked player loading loops if we throw and retry over and over again with redraws

        return $"{Pair.PairUIDName}/{objectKind}";
    }

    private async Task<(List<FileReplacementData> MissingFiles, HashSet<string> LocallyPresentFiles, Dictionary<(string GamePath, string? Hash), string> ModdedDictionary)>
        TryCalculateModdedDictionary(Guid applicationBase, CharacterData charaData, CompressedAlternateUsage compressedAlternateUsage, ConcurrentDictionary<string, string> compressionSubstitutions,
            CancellationToken token, DataApplication? application = null)
    {
        Stopwatch st = Stopwatch.StartNew();
        List<FileReplacementData> missingFiles = [];
        HashSet<string> locallyPresentFiles = [];
        Dictionary<(string GamePath, string? Hash), string> moddedDictionary = [];
        Dictionary<(string GamePath, string? Hash), string> outputDict = [];
        List<FileReplacementData> replacementList = [];
        List<FileReplacementData> fileSwapList = [];
        HashSet<string> sourceHashes = new(StringComparer.Ordinal);
        HashSet<string> nonTextureHashes = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> invalidPaths = new(StringComparer.OrdinalIgnoreCase);
        int invalidReplacementCount = 0;

        foreach (var replacements in charaData.FileReplacements.Values)
        {
            foreach (var replacement in replacements)
            {
                if (!string.IsNullOrWhiteSpace(replacement.FileSwapPath))
                {
                    fileSwapList.Add(replacement);

                    continue;
                }

                if (string.IsNullOrWhiteSpace(replacement.Hash))
                {
                    invalidReplacementCount++;

                    foreach (var gamePath in replacement.GamePaths)
                    {
                        invalidPaths.Add(gamePath);
                    }

                    continue;
                }

                replacementList.Add(replacement);
                sourceHashes.Add(replacement.Hash);
                if (replacement.GamePaths.Length == 0 || replacement.GamePaths.Any(path => !path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) 
                && !path.EndsWith(".atex", StringComparison.OrdinalIgnoreCase)))
                {
                    nonTextureHashes.Add(replacement.Hash);
                }
            }
        }

        if (invalidReplacementCount > 0)
        {
            Logger.LogWarning("[BASE-{applicationBase}] Ignoring {count} replacement(s) without a hash or file swap path for {pair} Paths: {paths}",
                applicationBase, invalidReplacementCount, Pair.PairUIDName, string.Join(", ", invalidPaths));
        }

        try
        {
            if (compressedAlternateUsage != CompressedAlternateUsage.AlwaysSourceQuality
                && compressedAlternateUsage != CompressedAlternateUsage.CompressedNewDownloads
                && compressedAlternateUsage != CompressedAlternateUsage.AlwaysCompressed)
            {
                throw new ArgumentException("Invalid compressed alternate usage specified!", nameof(compressedAlternateUsage));
            }

            Dictionary<string, (bool Confirmed, string? AlternateHash)> alternateInfo = [];
            HashSet<string> initialLookupHashes = new(StringComparer.OrdinalIgnoreCase);

            if (compressedAlternateUsage == CompressedAlternateUsage.AlwaysSourceQuality)
            {
                initialLookupHashes.UnionWith(sourceHashes);
            }
            else
            {
                foreach (var sourceHash in sourceHashes)
                {
                    token.ThrowIfCancellationRequested();

                    if (nonTextureHashes.Contains(sourceHash))
                    {
                        alternateInfo[sourceHash] = (true, null);
                        initialLookupHashes.Add(sourceHash);

                        continue;
                    }

                    var confirmed = _compressedAlternateManager.TryGetCachedCompressedAlternate(sourceHash, out var alternateHash);
                    alternateInfo[sourceHash] = (confirmed, alternateHash);

                    if (compressedAlternateUsage == CompressedAlternateUsage.AlwaysCompressed && confirmed && alternateHash != null)
                    {
                        initialLookupHashes.Add(alternateHash);
                    }
                    else
                    {
                        initialLookupHashes.Add(sourceHash);
                    }
                }
            }

            var fileCachesByHash = await _fileDbManager.GetFirstFileCacheEntitiesByHashes(initialLookupHashes, token).ConfigureAwait(false);

            // filter out non-tex files and files smaller than 4KB since we're never going to have alternates for them anyway
            if (compressedAlternateUsage != CompressedAlternateUsage.AlwaysSourceQuality)
            {
                foreach (var sourceHash in sourceHashes)
                {
                    if (!nonTextureHashes.Contains(sourceHash) && fileCachesByHash.TryGetValue(sourceHash, out var sourceFileCache))
                    {
                        if (sourceFileCache != null && sourceFileCache.Size >= 0 && sourceFileCache.Size < 4096)
                        {
                            _compressedAlternateManager.SetCompressedAlternate(sourceHash, null, neverWillHaveAlternate: true);
                            alternateInfo[sourceHash] = (true, null);
                        }
                    }
                }
            }

            if (compressedAlternateUsage == CompressedAlternateUsage.CompressedNewDownloads)
            {
                HashSet<string> alternateHashesToLookup = new(StringComparer.OrdinalIgnoreCase);

                foreach (var sourceHash in sourceHashes)
                {
                    fileCachesByHash.TryGetValue(sourceHash, out var sourceFileCache);
                    var alternate = alternateInfo[sourceHash];

                    if (sourceFileCache == null && alternate.Confirmed && alternate.AlternateHash != null)
                    {
                        alternateHashesToLookup.Add(alternate.AlternateHash);
                    }
                }

                if (alternateHashesToLookup.Count > 0)
                {
                    var alternateFileCaches = await _fileDbManager.GetFirstFileCacheEntitiesByHashes(alternateHashesToLookup, token).ConfigureAwait(false);

                    foreach (var alternateFileCache in alternateFileCaches)
                    {
                        fileCachesByHash[alternateFileCache.Key] = alternateFileCache.Value;
                    }
                }
            }

            if (application != null && _pairDataApplicationManager.AdaptiveEnabled)
            {
                application.CheckedFiles = fileCachesByHash;
            }

            foreach (var item in replacementList)
            {
                token.ThrowIfCancellationRequested();

                var sourceHash = item.Hash;
                var selectedHash = sourceHash;
                var alternateSelected = false;

                fileCachesByHash.TryGetValue(sourceHash, out var fileCache);

                if (compressedAlternateUsage != CompressedAlternateUsage.AlwaysSourceQuality)
                {
                    var alternate = alternateInfo[sourceHash];
                    var useAlternate = alternate.Confirmed && alternate.AlternateHash != null
                        && (compressedAlternateUsage == CompressedAlternateUsage.AlwaysCompressed || fileCache == null);

                    if (useAlternate)
                    {
                        selectedHash = alternate.AlternateHash!;
                        alternateSelected = true;
                        compressionSubstitutions[sourceHash] = selectedHash;
                        fileCachesByHash.TryGetValue(selectedHash, out fileCache);

                        Logger.LogTrace("CompressSubstitution[{character}]: {path} is [{new}] instead of source [{old}] (TryCalculateModdedDictionary)",
                                PlayerName, string.Join(',', item.GamePaths), selectedHash, sourceHash);
                    }
                    else if (compressedAlternateUsage == CompressedAlternateUsage.AlwaysCompressed && !alternate.Confirmed)
                    {
                        if (fileCache != null)
                        {
                            Logger.LogTrace("CompressSubstitution[{character}]: sending {path} source [{old}] for re-download to check for alternates (TryCalculateModdedDictionary)",
                                    PlayerName, string.Join(',', item.GamePaths), sourceHash);

                            locallyPresentFiles.Add(sourceHash);
                        }

                        fileCache = null;
                    }
                }

                if (fileCache != null)
                {
                    if (!Path.HasExtension(fileCache.ResolvedFilepath))
                    {
                        fileCache = _fileDbManager.MigrateFileHashToExtension(fileCache, Path.GetExtension(item.GamePaths[0]).TrimStart('.'));
                        fileCachesByHash[selectedHash] = fileCache;
                    }

                    foreach (var gamePath in item.GamePaths)
                    {
                        outputDict[(gamePath, selectedHash)] = fileCache.ResolvedFilepath;
                    }
                }
                else
                {
                    Logger.LogTrace("Missing file: {hash}", selectedHash);

                    if (alternateSelected)
                    {
                        missingFiles.Add(new FileReplacementData()
                        {
                            GamePaths = item.GamePaths,
                            Hash = selectedHash,
                        });
                    }
                    else
                    {
                        missingFiles.Add(item);
                    }
                }
            }

            moddedDictionary = outputDict;

            foreach (var item in fileSwapList)
            {
                foreach (var gamePath in item.GamePaths)
                {
                    Logger.LogTrace("[BASE-{appBase}] Adding file swap for {path}: {fileSwap}", applicationBase, gamePath, item.FileSwapPath);
                    moddedDictionary[(gamePath, null)] = item.FileSwapPath;
                }
            }
        }
        catch (OperationCanceledException)
        {
            locallyPresentFiles = [];
            Logger.LogDebug("[BASE-{appBase}] Calculation of replacements was cancelled", applicationBase);
        }
        catch (Exception ex)
        {
            locallyPresentFiles = [];
            Logger.LogError(ex, "[BASE-{appBase}] Something went wrong during calculation replacements", applicationBase);
        }

        st.Stop();
        Logger.LogDebug("[BASE-{appBase}] ModdedPaths calculated in {time}ms, missing files: {count}, total files: {total}",
            applicationBase, st.ElapsedMilliseconds, missingFiles.Count, moddedDictionary.Count);

        return (missingFiles, locallyPresentFiles, moddedDictionary);
    }

    /// <summary>
    /// Determines whether to use compressed alternate files for this pair.
    /// </summary>
    /// <returns></returns>
    private CompressedAlternateUsage ComputeCompressedAlternateUsage()
    {
        // whitelist check
        if (_performanceConfigurationManager.HasOverride(PairOverrideList.AutoTextureCompression, Pair.UserData))
        {
            return CompressedAlternateUsage.AlwaysSourceQuality;
        }

        // TODO: Implement finer-grained rules around whether this pair should use compressed alternate files
        return _performanceConfig.Current.TextureCompressionModeOrDefault;
    }

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        ForgetAppearance();
        base.Dispose(disposing);

        var charaHandler = _charaHandler ?? Pair.CachedPlayer?.CharacterHandler;
        if (charaHandler != null)
        {
            charaHandler.DrawCompleted -= OnCharacterDrawCompleted;
        }

        Stopwatch stopwatch = Stopwatch.StartNew();
        SetUploading(isUploading: false);
        var name = string.IsNullOrEmpty(Pair.PlayerName) ? charaHandler?.Name ?? string.Empty : Pair.PlayerName;
        Logger.LogDebug("Disposing {name} ({user})", name, Pair);
        try
        {
            Interlocked.Exchange(ref _dataApplicationCancellationTokenSource, null).CancelDispose();
            _downloadManager.Dispose();

            if (!string.IsNullOrEmpty(name))
            {
                Mediator.Publish(new EventMessage(new Event(name, Pair.UserData, nameof(PairDataApplicationHandler), EventSeverity.Informational, "Pair cleanup started.")));
            }

            // During unload the application manager reverts all active handlers on the framework thread.
            if (!_pairDataApplicationManager.IsStopping)
            {
                _pairDataApplicationManager.RunPairActionOnFrameworkThread(() => _pairDataApplicationManager.RevertPairOnFramework(this)).GetAwaiter().GetResult();
            }
        }
        catch (Exception ex)
        {
            Pair.PublishEvent(nameof(PairDataApplicationHandler), "Could not fully restore the original appearance.", EventSeverity.Warning, coalesce: true);
            Logger.LogWarning(ex, "Error on disposal of {name}", name);
        }
        finally
        {
            stopwatch.Stop();
            Logger.LogDebug("Disposing {name} complete in {elapsedMs}ms", name, stopwatch.ElapsedMilliseconds);
        }
    }

    private void OnCharacterDrawCompleted(ushort characterIndex) => UpdateVanillaAppearanceOnFramework(characterIndex, Guid.Empty);

    private void UpdateVanillaAppearanceOnFramework(ushort characterIndex, Guid applicationId)
    {
        if (_disposed || !_keepVanillaAppearance || !_ipcManager.Glamourer.APIAvailable || _dalamudUtil.IsZoning || _dalamudUtil.IsInCutscene || _dalamudUtil.IsOccupiedInCutSceneEvent || _dalamudUtil.IsInGpose)
        {
            return;
        }

        if (_pairDataApplicationManager.TryRevertPendingPairOnFramework(Pair.ContendId, ObjectKind.Player)
            && _ipcManager.Glamourer.TryLockVanillaAppearanceOnFramework(characterIndex, applicationId))
        {
            _appliedChanges.Add((ObjectKind.Player, PlayerChanges.Glamourer));
        }
    }
}
