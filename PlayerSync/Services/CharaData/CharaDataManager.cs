using Dalamud.Game.ClientState.Objects.Types;
using K4os.Compression.LZ4.Legacy;
using MareSynchronos.API.Data;
using MareSynchronos.API.Dto.CharaData;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Configurations;
using MareSynchronos.PlayerData;
using MareSynchronos.PlayerData.Factories;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services.CharaData.Models;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Utils;
using MareSynchronos.WebAPI;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Text;

namespace MareSynchronos.Services;

public sealed partial class CharaDataManager : DisposableMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly CharaDataConfigService _configService;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly CharaDataFileHandler _fileHandler;
    private readonly IpcManager _ipcManager;
    private readonly PairManager _pairManager;
    private readonly CharaDataNearbyManager _nearbyManager;
    private readonly CharaDataCharacterHandler _characterHandler;

    private readonly ConcurrentDictionary<string, CharaDataMetaInfoExtendedDto?> _metaInfoCache = [];
    private readonly List<CharaDataMetaInfoExtendedDto> _nearbyData = [];
    private readonly Dictionary<string, CharaDataFullExtendedDto> _ownCharaData = [];
    private readonly Dictionary<string, Task> _sharedMetaInfoTimeoutTasks = [];
    private readonly Dictionary<UserData, List<CharaDataMetaInfoExtendedDto>> _sharedWithYouData = [];
    private readonly Dictionary<string, CharaDataExtendedUpdateDto> _updateDtos = [];

    private CancellationTokenSource _applicationCts = new();
    private CancellationTokenSource _charaDataCreateCts = new();
    private CancellationTokenSource _connectCts = new();
    private CancellationTokenSource _getAllDataCts = new();
    private CancellationTokenSource _getSharedDataCts = new();
    private CancellationTokenSource _uploadCts = new();

    public CharaDataManager(ILogger<CharaDataManager> logger, ApiController apiController,
        CharaDataFileHandler charaDataFileHandler,
        MareMediator mareMediator, IpcManager ipcManager, DalamudUtilService dalamudUtilService,
        FileDownloadManagerFactory fileDownloadManagerFactory,
        CharaDataConfigService charaDataConfigService, CharaDataNearbyManager charaDataNearbyManager,
        CharaDataCharacterHandler charaDataCharacterHandler, PairManager pairManager) : base(logger, mareMediator)
    {
        _apiController = apiController;
        _fileHandler = charaDataFileHandler;
        _ipcManager = ipcManager;
        _dalamudUtilService = dalamudUtilService;
        _configService = charaDataConfigService;
        _nearbyManager = charaDataNearbyManager;
        _characterHandler = charaDataCharacterHandler;
        _pairManager = pairManager;
        mareMediator.Subscribe<ConnectedMessage>(this, (msg) =>
        {
            _connectCts?.Cancel();
            _connectCts?.Dispose();
            _connectCts = new();
            _ownCharaData.Clear();
            _metaInfoCache.Clear();
            _sharedWithYouData.Clear();
            _updateDtos.Clear();
            Initialized = false;
            MaxCreatableCharaData = string.IsNullOrEmpty(msg.Connection.User.Alias)
                ? msg.Connection.ServerInfo.MaxCharaData
                : msg.Connection.ServerInfo.MaxCharaDataVanity;
            if (_configService.Current.DownloadMcdDataOnConnection)
            {
                var token = _connectCts.Token;
                _ = GetAllData(token);
                _ = GetAllSharedData(token);
            }
        });
        mareMediator.Subscribe<DisconnectedMessage>(this, (msg) =>
        {
            _ownCharaData.Clear();
            _metaInfoCache.Clear();
            _sharedWithYouData.Clear();
            _updateDtos.Clear();
            Initialized = false;
        });
    }

    public Task? AttachingPoseTask { get; private set; }
    public Task? CharaUpdateTask { get; set; }
    public string DataApplicationProgress { get; private set; } = string.Empty;
    public Task? DataApplicationTask { get; private set; }
    public Task<(string Output, bool Success)>? DataCreationTask { get; private set; }
    public Task? DataGetTimeoutTask { get; private set; }
    public Task<(string Result, bool Success)>? DownloadMetaInfoTask { get; private set; }
    public Task<List<CharaDataFullExtendedDto>>? GetAllDataTask { get; private set; }
    public Task<List<CharaDataMetaInfoDto>>? GetSharedWithYouTask { get; private set; }
    public Task? GetSharedWithYouTimeoutTask { get; private set; }
    public IEnumerable<HandledCharaDataEntry> HandledCharaData => _characterHandler.HandledCharaData;
    public bool Initialized { get; private set; }
    public CharaDataMetaInfoExtendedDto? LastDownloadedMetaInfo { get; private set; }
    public Task<(MareCharaFileHeader LoadedFile, long ExpectedLength)>? LoadedMcdfHeader { get; private set; }
    public int MaxCreatableCharaData { get; private set; }
    public Task? McdfApplicationTask { get; private set; }
    public List<CharaDataMetaInfoExtendedDto> NearbyData => _nearbyData;
    public IDictionary<string, CharaDataFullExtendedDto> OwnCharaData => _ownCharaData;
    public IDictionary<UserData, List<CharaDataMetaInfoExtendedDto>> SharedWithYouData => _sharedWithYouData;
    public Task? UiBlockingComputation { get; private set; }
    public ValueProgress<string>? UploadProgress { get; private set; }
    public Task<(string Output, bool Success)>? UploadTask { get; set; }
    public bool BrioAvailable => _ipcManager.Brio.APIAvailable;

    public Task ApplyCharaData(CharaDataDownloadDto dataDownloadDto, string charaName)
    {
        return UiBlockingComputation = DataApplicationTask = Task.Run(async () =>
        {
            if (string.IsNullOrEmpty(charaName)) return;

            CharaDataMetaInfoDto metaInfo = new(dataDownloadDto.Id, dataDownloadDto.Uploader)
            {
                CanBeDownloaded = true,
                Description = $"Data from {dataDownloadDto.Uploader.AliasOrUID} for {dataDownloadDto.Id}",
                UpdatedDate = dataDownloadDto.UpdatedDate,
            };

            await DownloadAndAplyDataAsync(charaName, dataDownloadDto, metaInfo, _gposeCompressedAlternateUsage, false).ConfigureAwait(false);
        });
    }

    public Task ApplyCharaData(CharaDataMetaInfoDto dataMetaInfoDto, string charaName)
    {
        return UiBlockingComputation = DataApplicationTask = Task.Run(async () =>
        {
            if (string.IsNullOrEmpty(charaName)) return;

            var download = await _apiController.CharaDataDownload(dataMetaInfoDto.Uploader.UID + ":" + dataMetaInfoDto.Id).ConfigureAwait(false);
            if (download == null)
            {
                DataApplicationTask = null;
                return;
            }

            await DownloadAndAplyDataAsync(charaName, download, dataMetaInfoDto, _gposeCompressedAlternateUsage, false).ConfigureAwait(false);
        });
    }

    private const CompressedAlternateUsage _gposeCompressedAlternateUsage = CompressedAlternateUsage.AlwaysSourceQuality;

    public async Task ApplyCharaDataToGposeTarget(CharaDataMetaInfoDto dataMetaInfoDto)
    {
        var charaName = await _dalamudUtilService.RunOnFrameworkThread(() => _dalamudUtilService.GetGposeTargetOnFramework()?.Name.ToString(), _dalamudUtilService.ApplicationStopping).ConfigureAwait(false);
        if (charaName == null)
        {
            return;
        }
        UiBlockingComputation = DataApplicationTask = Task.Run(async () =>
        {
            var download = await _apiController.CharaDataDownload(dataMetaInfoDto.Uploader.UID + ":" + dataMetaInfoDto.Id).ConfigureAwait(false);
            if (download == null)
            {
                DataApplicationTask = null;

                return;
            }
            await DownloadAndAplyDataAsync(charaName, download, dataMetaInfoDto, _gposeCompressedAlternateUsage, false,
                () => _dalamudUtilService.GetGposeCharacterFromObjectTableByName(charaName), gposeTarget: true).ConfigureAwait(false);
        });
        await DataApplicationTask.ConfigureAwait(false);
    }

    public async Task ApplyOwnDataToGposeTarget(CharaDataFullExtendedDto dataDto)
    {
        var charaName = await _dalamudUtilService.RunOnFrameworkThread(() => _dalamudUtilService.GetGposeTargetOnFramework()?.Name.ToString(), _dalamudUtilService.ApplicationStopping).ConfigureAwait(false);
        if (charaName == null)
        {
            return;
        }
        CharaDataDownloadDto downloadDto = new(dataDto.Id, dataDto.Uploader)
        {
            CustomizeData = dataDto.CustomizeData,
            Description = dataDto.Description,
            FileGamePaths = dataDto.FileGamePaths,
            GlamourerData = dataDto.GlamourerData,
            FileSwaps = dataDto.FileSwaps,
            ManipulationData = dataDto.ManipulationData,
            UpdatedDate = dataDto.UpdatedDate
        };

        CharaDataMetaInfoDto metaInfoDto = new(dataDto.Id, dataDto.Uploader)
        {
            CanBeDownloaded = true,
            Description = dataDto.Description,
            PoseData = dataDto.PoseData,
            UpdatedDate = dataDto.UpdatedDate,
        };

        UiBlockingComputation = DataApplicationTask = DownloadAndAplyDataAsync(charaName, downloadDto, metaInfoDto, _gposeCompressedAlternateUsage, false,
            () => _dalamudUtilService.GetGposeCharacterFromObjectTableByName(charaName), gposeTarget: true);
    }

    public Task ApplyPoseData(PoseEntry pose, string targetName)
    {
        return UiBlockingComputation = Task.Run(async () =>
        {
            if (string.IsNullOrEmpty(pose.PoseData))
            {
                return;
            }
            var poseJson = Encoding.UTF8.GetString(LZ4Wrapper.Unwrap(Convert.FromBase64String(pose.PoseData)));
            if (string.IsNullOrEmpty(poseJson))
            {
                return;
            }
            await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                var actor = _dalamudUtilService.GetGposeCharacterFromObjectTableByName(targetName);
                if (actor != null)
                {
                    _ipcManager.Brio.SetPose(actor, poseJson);
                }
            }, _dalamudUtilService.ApplicationStopping).ConfigureAwait(false);
        });
    }

    public Task ApplyPoseDataToGPoseTarget(PoseEntry pose)
    {
        return UiBlockingComputation = Task.Run(async () =>
        {
            if (string.IsNullOrEmpty(pose.PoseData))
            {
                return;
            }
            var poseJson = Encoding.UTF8.GetString(LZ4Wrapper.Unwrap(Convert.FromBase64String(pose.PoseData)));
            await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                var actor = _dalamudUtilService.GetGposeTargetOnFramework();
                if (actor?.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc)
                {
                    _ipcManager.Brio.SetPose(actor, poseJson);
                }
            }, _dalamudUtilService.ApplicationStopping).ConfigureAwait(false);
        });
    }

    public Task ApplyWorldDataToTarget(PoseEntry pose, string targetName)
    {
        return UiBlockingComputation = _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            if (pose.WorldData == null)
            {
                return;
            }
            var actor = _dalamudUtilService.GetGposeCharacterFromObjectTableByName(targetName);
            if (actor != null)
            {
                _ipcManager.Brio.ApplyTransform(actor, pose.WorldData.Value);
            }
        }, _dalamudUtilService.ApplicationStopping);
    }

    public Task ApplyWorldDataToGPoseTarget(PoseEntry pose)
    {
        return UiBlockingComputation = _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            var actor = _dalamudUtilService.GetGposeTargetOnFramework();
            if (actor?.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc && pose.WorldData is { } worldData)
            {
                _ipcManager.Brio.ApplyTransform(actor, worldData);
            }
        }, _dalamudUtilService.ApplicationStopping);
    }

    public void AttachWorldData(PoseEntry pose, CharaDataExtendedUpdateDto updateDto)
    {
        AttachingPoseTask = Task.Run(async () =>
        {
            var worldData = await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                var local = _dalamudUtilService.GetPlayerCharacter();
                if (local == null)
                {
                    return default;
                }
                ICharacter? actor = _dalamudUtilService.IsInGpose ? _dalamudUtilService.GetGposeCharacterFromObjectTableByName(local.Name.ToString()) : local;
                if (actor == null)
                {
                    return default;
                }
                var data = _ipcManager.Brio.GetTransform(actor);
                if (data != default)
                {
                    data.LocationInfo = _dalamudUtilService.GetMapData();
                }

                return data;
            }, _dalamudUtilService.ApplicationStopping).ConfigureAwait(false);
            if (worldData == default)
            {
                return;
            }
            Logger.LogTrace("World data serialized: {data}", worldData);
            pose.WorldData = worldData;
            updateDto.UpdatePoseList();
        });
    }

    public Task<(bool CanApply, string TargetName)> CanApplyInGpose()
    {
        return _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            var actor = _dalamudUtilService.GetGposeTargetOnFramework();

            return (_dalamudUtilService.IsInGpose && actor?.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc, actor?.Name.ToString() ?? "Invalid Target");
        }, _dalamudUtilService.ApplicationStopping);
    }

    public void CancelDataApplication()
    {
        _applicationCts.Cancel();
    }

    public void CancelUpload()
    {
        _uploadCts.Cancel();
    }

    public void CreateCharaDataEntry(CancellationToken cancelToken)
    {
        UiBlockingComputation = DataCreationTask = Task.Run(async () =>
        {
            var result = await _apiController.CharaDataCreate().ConfigureAwait(false);
            _ = Task.Run(async () =>
            {
                _charaDataCreateCts = _charaDataCreateCts.CancelRecreate();
                using var ct = CancellationTokenSource.CreateLinkedTokenSource(_charaDataCreateCts.Token, cancelToken);
                await Task.Delay(TimeSpan.FromSeconds(10), ct.Token).ConfigureAwait(false);
                DataCreationTask = null;
            });


            if (result == null)
                return ("Failed to create character data, see log for more information", false);

            await AddOrUpdateDto(result).ConfigureAwait(false);

            return ("Created Character Data", true);
        });
    }

    public async Task DeleteCharaData(CharaDataFullExtendedDto dto)
    {
        var ret = await _apiController.CharaDataDelete(dto.Id).ConfigureAwait(false);
        if (ret)
        {
            _ownCharaData.Remove(dto.Id);
            _metaInfoCache.Remove(dto.FullId, out _);
        }
        DistributeMetaInfo();
    }

    public void DownloadMetaInfo(string importCode, bool store = true)
    {
        DownloadMetaInfoTask = Task.Run(async () =>
        {
            try
            {
                if (store)
                {
                    LastDownloadedMetaInfo = null;
                }
                var metaInfo = await _apiController.CharaDataGetMetainfo(importCode).ConfigureAwait(false);
                _sharedMetaInfoTimeoutTasks[importCode] = Task.Delay(TimeSpan.FromSeconds(10));
                if (metaInfo == null)
                {
                    _metaInfoCache[importCode] = null;
                    return ("Failed to download meta info for this code. Check if the code is valid and you have rights to access it.", false);
                }
                await CacheData(metaInfo).ConfigureAwait(false);
                if (store)
                {
                    LastDownloadedMetaInfo = await CharaDataMetaInfoExtendedDto.Create(metaInfo, _dalamudUtilService).ConfigureAwait(false);
                }
                return ("Ok", true);
            }
            finally
            {
                if (!store)
                    DownloadMetaInfoTask = null;
            }
        });
    }

    public async Task GetAllData(CancellationToken cancelToken)
    {
        foreach (var data in _ownCharaData)
        {
            _metaInfoCache.Remove(data.Key, out _);
        }
        _ownCharaData.Clear();
        UiBlockingComputation = GetAllDataTask = Task.Run(async () =>
        {
            _getAllDataCts = _getAllDataCts.CancelRecreate();
            var result = await _apiController.CharaDataGetOwn().ConfigureAwait(false);

            Initialized = true;

            if (result.Any())
            {
                DataGetTimeoutTask = Task.Run(async () =>
                {
                    using var ct = CancellationTokenSource.CreateLinkedTokenSource(_getAllDataCts.Token, cancelToken);
#if !DEBUG
                    await Task.Delay(TimeSpan.FromMinutes(1), ct.Token).ConfigureAwait(false);
#else
                    await Task.Delay(TimeSpan.FromSeconds(5), ct.Token).ConfigureAwait(false);
#endif
                });
            }

            return result.OrderBy(u => u.CreatedDate).Select(k => new CharaDataFullExtendedDto(k)).ToList();
        });

        var result = await GetAllDataTask.ConfigureAwait(false);
        foreach (var item in result)
        {
            await AddOrUpdateDto(item).ConfigureAwait(false);
        }

        foreach (var id in _updateDtos.Keys.Where(r => !result.Exists(res => string.Equals(res.Id, r, StringComparison.Ordinal))).ToList())
        {
            _updateDtos.Remove(id);
        }
        GetAllDataTask = null;
    }

    public async Task GetAllSharedData(CancellationToken token)
    {
        Logger.LogDebug("Getting Shared with You Data");

        UiBlockingComputation = GetSharedWithYouTask = _apiController.CharaDataGetShared();
        _sharedWithYouData.Clear();

        GetSharedWithYouTimeoutTask = Task.Run(async () =>
        {
            _getSharedDataCts = _getSharedDataCts.CancelRecreate();
            using var ct = CancellationTokenSource.CreateLinkedTokenSource(_getSharedDataCts.Token, token);
#if !DEBUG
            await Task.Delay(TimeSpan.FromMinutes(1), ct.Token).ConfigureAwait(false);
#else
            await Task.Delay(TimeSpan.FromSeconds(5), ct.Token).ConfigureAwait(false);
#endif
            GetSharedWithYouTimeoutTask = null;
            Logger.LogDebug("Finished Shared with You Data Timeout");
        });

        var result = await GetSharedWithYouTask.ConfigureAwait(false);
        foreach (var grouping in result.GroupBy(r => r.Uploader))
        {
            var pair = _pairManager.GetPairByUID(grouping.Key.UID);
            if (pair?.IsPaused ?? false) continue;
            List<CharaDataMetaInfoExtendedDto> newList = new();
            foreach (var item in grouping)
            {
                var extended = await CharaDataMetaInfoExtendedDto.Create(item, _dalamudUtilService).ConfigureAwait(false);
                newList.Add(extended);
                CacheData(extended);
            }
            _sharedWithYouData[grouping.Key] = newList;
        }

        DistributeMetaInfo();

        Logger.LogDebug("Finished getting Shared with You Data");
        GetSharedWithYouTask = null;
    }

    public CharaDataExtendedUpdateDto? GetUpdateDto(string id)
    {
        if (_updateDtos.TryGetValue(id, out var dto))
        {
            return dto;
        }

        return null;
    }

    public bool IsInTimeout(string key)
    {
        if (!_sharedMetaInfoTimeoutTasks.TryGetValue(key, out var task)) return false;
        return !task?.IsCompleted ?? false;
    }

    public Task<(MareCharaFileHeader LoadedFile, long ExpectedLength)> LoadMcdf(string filePath)
    {
        LoadedMcdfHeader = _fileHandler.LoadCharaFileHeader(filePath);

        return LoadedMcdfHeader;
    }

    public void McdfApplyToTarget(string charaName, (MareCharaFileHeader LoadedFile, long ExpectedLength)? loadedHeader = null)
    {
        if (loadedHeader == null && (LoadedMcdfHeader == null || !LoadedMcdfHeader.IsCompletedSuccessfully))
        {
            return;
        }
        var header = loadedHeader ?? LoadedMcdfHeader!.Result;

        List<string> actuallyExtractedFiles = [];

        UiBlockingComputation = McdfApplicationTask = Task.Run(async () =>
        {
            Guid applicationId = Guid.NewGuid();
            try
            {
                var target = await _dalamudUtilService.RunOnFrameworkThread(() =>
                    (Present: _dalamudUtilService.GetGposeCharacterFromObjectTableByName(charaName) != null,
                        IsSelf: string.Equals(_dalamudUtilService.GetPlayerName(), charaName, StringComparison.Ordinal)), _dalamudUtilService.ApplicationStopping).ConfigureAwait(false);
                if (!target.Present)
                {
                    return;
                }
                long expectedExtractedSize = header.ExpectedLength;
                var charaFile = header.LoadedFile;
                DataApplicationProgress = "Extracting MCDF data";

                var extractedFiles = _fileHandler.McdfExtractFiles(charaFile, expectedExtractedSize, actuallyExtractedFiles);

                foreach (var entry in charaFile.CharaFileData.FileSwaps.SelectMany(k => k.GamePaths, (k, p) => new KeyValuePair<string, string>(p, k.FileSwapPath)))
                {
                    extractedFiles[entry.Key] = entry.Value;
                }

                _dalamudUtilService.ApplicationStopping.ThrowIfCancellationRequested();
                DataApplicationProgress = "Applying MCDF data";

                var extended = await CharaDataMetaInfoExtendedDto.Create(new(charaFile.FilePath, new UserData(string.Empty)), _dalamudUtilService)
                    .ConfigureAwait(false);
                await ApplyDataAsync(applicationId, charaName, () => _dalamudUtilService.GetGposeCharacterFromObjectTableByName(charaName),
                    target.IsSelf, true, false, extended,
                    extractedFiles, charaFile.CharaFileData.ManipulationData, charaFile.CharaFileData.GlamourerData,
                    charaFile.CharaFileData.CustomizePlusData, _dalamudUtilService.ApplicationStopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_dalamudUtilService.ApplicationStopping.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to extract MCDF");
                throw;
            }
            finally
            {
                // delete extracted files
                foreach (var file in actuallyExtractedFiles)
                {
                    File.Delete(file);
                }
            }
        });
    }

    public async Task McdfApplyToGposeTarget()
    {
        var apply = await CanApplyInGpose().ConfigureAwait(false);
        if (apply.CanApply)
        {
            McdfApplyToTarget(apply.TargetName);
            if (McdfApplicationTask != null)
            {
                await McdfApplicationTask.ConfigureAwait(false);
            }
        }
    }

    public void SaveMareCharaFile(string description, string filePath)
    {
        UiBlockingComputation = Task.Run(async () => await _fileHandler.SaveCharaFileAsync(description, filePath).ConfigureAwait(false));
    }

    public void SetAppearanceData(string dtoId)
    {
        var hasDto = _ownCharaData.TryGetValue(dtoId, out var dto);
        if (!hasDto || dto == null) return;

        var hasUpdateDto = _updateDtos.TryGetValue(dtoId, out var updateDto);
        if (!hasUpdateDto || updateDto == null) return;

        UiBlockingComputation = Task.Run(async () =>
        {
            await _fileHandler.UpdateCharaDataAsync(updateDto).ConfigureAwait(false);
        });
    }

    public Task<HandledCharaDataEntry?> SpawnAndApplyData(CharaDataDownloadDto charaDataDownloadDto)
    {
        var task = Task.Run(async () =>
        {
            var newActor = await _dalamudUtilService.RunOnFrameworkThread(() => _ipcManager.Brio.SpawnActor()?.Name.ToString(), _dalamudUtilService.ApplicationStopping).ConfigureAwait(false);
            if (newActor == null)
            {
                return null;
            }
            await Task.Delay(TimeSpan.FromSeconds(1), _dalamudUtilService.ApplicationStopping).ConfigureAwait(false);
            await ApplyCharaData(charaDataDownloadDto, newActor).ConfigureAwait(false);

            return _characterHandler.HandledCharaData.FirstOrDefault(f => string.Equals(f.Name, newActor, StringComparison.Ordinal));
        });
        UiBlockingComputation = task;

        return task;
    }

    public Task<HandledCharaDataEntry?> SpawnAndApplyData(CharaDataMetaInfoDto charaDataMetaInfoDto)
    {
        var task = Task.Run(async () =>
        {
            var newActor = await _dalamudUtilService.RunOnFrameworkThread(() => _ipcManager.Brio.SpawnActor()?.Name.ToString(), _dalamudUtilService.ApplicationStopping).ConfigureAwait(false);
            if (newActor == null)
            {
                return null;
            }
            await Task.Delay(TimeSpan.FromSeconds(1), _dalamudUtilService.ApplicationStopping).ConfigureAwait(false);
            await ApplyCharaData(charaDataMetaInfoDto, newActor).ConfigureAwait(false);

            return _characterHandler.HandledCharaData.FirstOrDefault(f => string.Equals(f.Name, newActor, StringComparison.Ordinal));
        });
        UiBlockingComputation = task;

        return task;
    }

    private async Task<CharaDataMetaInfoExtendedDto> CacheData(CharaDataFullExtendedDto ownCharaData)
    {
        var metaInfo = new CharaDataMetaInfoDto(ownCharaData.Id, ownCharaData.Uploader)
        {
            Description = ownCharaData.Description,
            UpdatedDate = ownCharaData.UpdatedDate,
            CanBeDownloaded = !string.IsNullOrEmpty(ownCharaData.GlamourerData) && (ownCharaData.OriginalFiles.Count == ownCharaData.FileGamePaths.Count),
            PoseData = ownCharaData.PoseData,
        };

        var extended = await CharaDataMetaInfoExtendedDto.Create(metaInfo, _dalamudUtilService, isOwnData: true).ConfigureAwait(false);
        _metaInfoCache[extended.FullId] = extended;
        DistributeMetaInfo();

        return extended;
    }

    private async Task<CharaDataMetaInfoExtendedDto> CacheData(CharaDataMetaInfoDto metaInfo, bool isOwnData = false)
    {
        var extended = await CharaDataMetaInfoExtendedDto.Create(metaInfo, _dalamudUtilService, isOwnData).ConfigureAwait(false);
        _metaInfoCache[extended.FullId] = extended;
        DistributeMetaInfo();

        return extended;
    }

    private readonly SemaphoreSlim _distributionSemaphore = new(1, 1);

    private void DistributeMetaInfo()
    {
        _distributionSemaphore.Wait();
        _nearbyManager.UpdateSharedData(_metaInfoCache.ToDictionary());
        _characterHandler.UpdateHandledData(_metaInfoCache.ToDictionary());
        _distributionSemaphore.Release();
    }

    private void CacheData(CharaDataMetaInfoExtendedDto charaData)
    {
        _metaInfoCache[charaData.FullId] = charaData;
    }

    public bool TryGetMetaInfo(string key, out CharaDataMetaInfoExtendedDto? metaInfo)
    {
        return _metaInfoCache.TryGetValue(key, out metaInfo);
    }

    public void UploadAllCharaData()
    {
        UiBlockingComputation = Task.Run(async () =>
        {
            foreach (var updateDto in _updateDtos.Values.Where(u => u.HasChanges))
            {
                CharaUpdateTask = CharaUpdateAsync(updateDto);
                await CharaUpdateTask.ConfigureAwait(false);
            }
        });
    }

    public void UploadCharaData(string id)
    {
        var hasUpdateDto = _updateDtos.TryGetValue(id, out var updateDto);
        if (!hasUpdateDto || updateDto == null) return;

        UiBlockingComputation = CharaUpdateTask = CharaUpdateAsync(updateDto);
    }

    public void UploadMissingFiles(string id)
    {
        var hasDto = _ownCharaData.TryGetValue(id, out var dto);
        if (!hasDto || dto == null) return;

        UiBlockingComputation = UploadTask = RestoreThenUpload(dto);
    }

    private async Task<(string Output, bool Success)> RestoreThenUpload(CharaDataFullExtendedDto dto)
    {
        var newDto = await _apiController.CharaDataAttemptRestore(dto.Id).ConfigureAwait(false);
        if (newDto == null)
        {
            _ownCharaData.Remove(dto.Id);
            _metaInfoCache.Remove(dto.FullId, out _);
            UiBlockingComputation = null;
            return ("No such DTO found", false);
        }

        await AddOrUpdateDto(newDto).ConfigureAwait(false);
        _ = _ownCharaData.TryGetValue(dto.Id, out var extendedDto);

        if (!extendedDto!.HasMissingFiles)
        {
            UiBlockingComputation = null;
            return ("Restored successfully", true);
        }

        var missingFileList = extendedDto!.MissingFiles.ToList();
        var result = await UploadFiles(missingFileList, async () =>
        {
            var newFilePaths = dto.FileGamePaths;
            foreach (var missing in missingFileList)
            {
                newFilePaths.Add(missing);
            }
            CharaDataUpdateDto updateDto = new(dto.Id)
            {
                FileGamePaths = newFilePaths
            };
            var res = await _apiController.CharaDataUpdate(updateDto).ConfigureAwait(false);
            await AddOrUpdateDto(res).ConfigureAwait(false);
        }).ConfigureAwait(false);

        UiBlockingComputation = null;
        return result;
    }

    internal void ApplyDataToSelf(CharaDataFullExtendedDto dataDto)
    {
        CharaDataDownloadDto downloadDto = new(dataDto.Id, dataDto.Uploader)
        {
            CustomizeData = dataDto.CustomizeData,
            Description = dataDto.Description,
            FileGamePaths = dataDto.FileGamePaths,
            GlamourerData = dataDto.GlamourerData,
            FileSwaps = dataDto.FileSwaps,
            ManipulationData = dataDto.ManipulationData,
            UpdatedDate = dataDto.UpdatedDate
        };

        CharaDataMetaInfoDto metaInfoDto = new(dataDto.Id, dataDto.Uploader)
        {
            CanBeDownloaded = true,
            Description = dataDto.Description,
            PoseData = dataDto.PoseData,
            UpdatedDate = dataDto.UpdatedDate,
        };

        UiBlockingComputation = DataApplicationTask = Task.Run(async () =>
        {
            var chara = await _dalamudUtilService.RunOnFrameworkThread(_dalamudUtilService.GetPlayerName, _dalamudUtilService.ApplicationStopping).ConfigureAwait(false);
            await DownloadAndAplyDataAsync(chara, downloadDto, metaInfoDto, _gposeCompressedAlternateUsage).ConfigureAwait(false);
        });
    }

    internal void AttachPoseData(PoseEntry pose, CharaDataExtendedUpdateDto updateDto)
    {
        AttachingPoseTask = Task.Run(async () =>
        {
            var poseData = await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                var local = _dalamudUtilService.GetPlayerCharacter();
                if (local == null)
                {
                    return null;
                }
                ICharacter? actor = _dalamudUtilService.IsInGpose ? _dalamudUtilService.GetGposeCharacterFromObjectTableByName(local.Name.ToString()) : local;

                return actor == null ? null : _ipcManager.Brio.GetPose(actor);
            }, _dalamudUtilService.ApplicationStopping).ConfigureAwait(false);
            if (poseData == null)
            {
                return;
            }
            var compressedByteData = LZ4Wrapper.WrapHC(Encoding.UTF8.GetBytes(poseData));
            pose.PoseData = Convert.ToBase64String(compressedByteData);
            updateDto.UpdatePoseList();
        });
    }

    internal void McdfSpawnApplyToGposeTarget()
    {
        UiBlockingComputation = Task.Run(async () =>
        {
            var newActor = await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                var actor = _ipcManager.Brio.SpawnActor();
                if (actor == null)
                {
                    return null;
                }
                unsafe
                {
                    _dalamudUtilService.GposeTarget = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)actor.Address;
                }

                return actor.Name.ToString();
            }, _dalamudUtilService.ApplicationStopping).ConfigureAwait(false);
            if (newActor == null)
            {
                return;
            }
            await Task.Delay(TimeSpan.FromSeconds(1), _dalamudUtilService.ApplicationStopping).ConfigureAwait(false);
            McdfApplyToTarget(newActor);
            if (McdfApplicationTask != null)
            {
                await McdfApplicationTask.ConfigureAwait(false);
            }
        });
    }

    internal void ApplyFullPoseDataToTarget(PoseEntry value, string targetName)
    {
        UiBlockingComputation = ApplyFullPoseData(value, targetName);
    }

    internal void ApplyFullPoseDataToGposeTarget(PoseEntry value)
    {
        UiBlockingComputation = ApplyFullPoseData(value, null);
    }

    private Task ApplyFullPoseData(PoseEntry value, string? targetName)
    {
        return Task.Run(async () =>
        {
            string? poseJson = string.IsNullOrEmpty(value.PoseData) ? null
                : Encoding.UTF8.GetString(LZ4Wrapper.Unwrap(Convert.FromBase64String(value.PoseData)));
            await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                if (!_dalamudUtilService.IsInGpose)
                {
                    return;
                }
                var actor = targetName == null ? _dalamudUtilService.GetGposeTargetOnFramework() : _dalamudUtilService.GetGposeCharacterFromObjectTableByName(targetName);
                if (actor == null || (targetName == null && actor.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc))
                {
                    return;
                }
                if (!string.IsNullOrEmpty(poseJson))
                {
                    _ipcManager.Brio.SetPose(actor, poseJson);
                }
                if (value.WorldData is { } worldData)
                {
                    var currentActor = targetName == null ? _dalamudUtilService.GetGposeTargetOnFramework() : _dalamudUtilService.GetGposeCharacterFromObjectTableByName(targetName);
                    if (currentActor != null)
                    {
                        _ipcManager.Brio.ApplyTransform(currentActor, worldData);
                    }
                }
            }, _dalamudUtilService.ApplicationStopping).ConfigureAwait(false);
        });
    }

    internal void SpawnAndApplyWorldTransform(CharaDataMetaInfoDto metaInfo, PoseEntry value)
    {
        UiBlockingComputation = Task.Run(async () =>
        {
            var actor = await SpawnAndApplyData(metaInfo).ConfigureAwait(false);
            if (actor == null)
            {
                return;
            }
            await ApplyFullPoseData(value, actor.Name).ConfigureAwait(false);
        });
    }

    internal unsafe void TargetGposeActor(HandledCharaDataEntry actor)
    {
        _dalamudUtilService.EnsureIsOnFramework();
        var gposeActor = _dalamudUtilService.GetGposeCharacterFromObjectTableByName(actor.Name);
        if (gposeActor != null)
        {
            _dalamudUtilService.GposeTarget = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)gposeActor.Address;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        UnsubscribeAll();
        try
        {
            await Task.WhenAll(_uploadCts.CancelAsync(), DataApplicationTask ?? Task.CompletedTask, McdfApplicationTask ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_dalamudUtilService.ApplicationStopping.IsCancellationRequested)
        {
            // ehe active appearance application was cancelled
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Character data application did not finish cleanly during shutdown");
        }

        await _dalamudUtilService.RunCleanupAsync(_characterHandler.RevertAllOnShutdown, cancellationToken).ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _getAllDataCts?.Cancel();
            _getAllDataCts?.Dispose();
            _getSharedDataCts?.Cancel();
            _getSharedDataCts?.Dispose();
            _charaDataCreateCts?.Cancel();
            _charaDataCreateCts?.Dispose();
            _uploadCts?.Cancel();
            _uploadCts?.Dispose();
            _applicationCts.Cancel();
            _applicationCts.Dispose();
            _connectCts?.Cancel();
            _connectCts?.Dispose();
        }
    }

    private async Task AddOrUpdateDto(CharaDataFullDto? dto)
    {
        if (dto == null) return;

        _ownCharaData[dto.Id] = new(dto);
        _updateDtos[dto.Id] = new(new(dto.Id), _ownCharaData[dto.Id]);

        await CacheData(_ownCharaData[dto.Id]).ConfigureAwait(false);
    }

    private async Task ApplyDataAsync(Guid applicationId, string charaName, Func<ICharacter?> getActor, bool isSelf, bool isGpose, bool autoRevert,
        CharaDataMetaInfoExtendedDto metaInfo, Dictionary<string, string> modPaths, string? manipData, string? glamourerData, string? customizeData, CancellationToken token)
    {
        HandledCharaDataEntry? entry = null;
        Guid penumbraCollection = Guid.Empty;
        bool succeeded = false;
        try
        {
            token.ThrowIfCancellationRequested();
            DataApplicationProgress = "Reverting previous Application";
            Logger.LogTrace("[{appId}] Reverting chara {chara}", applicationId, charaName);
            bool reverted = await _characterHandler.RevertHandledChara(charaName, isGpose).ConfigureAwait(false);
            if (reverted)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            string decodedScale = string.IsNullOrEmpty(customizeData) ? "{}" : Encoding.UTF8.GetString(Convert.FromBase64String(customizeData));
            try
            {
                DataApplicationProgress = "Applying Penumbra information";
                bool present = await _dalamudUtilService.RunOnFrameworkThread(() =>
                {
                    token.ThrowIfCancellationRequested();
                    var actor = getActor();
                    if (actor == null)
                    {
                        return false;
                    }
                    penumbraCollection = _ipcManager.Penumbra.CreateTemporaryCollectionOnFramework(Logger, metaInfo.Uploader.UID + metaInfo.Id);
                    if (penumbraCollection == Guid.Empty)
                    {
                        throw new InvalidDataException($"Cannot create temporary collection for {charaName}.");
                    }
                    if (!_ipcManager.Penumbra.AssignTemporaryCollectionOnFramework(penumbraCollection, actor.ObjectIndex))
                        throw new InvalidDataException($"Cannot assign temporary collection for {charaName}.");

                    entry = new(charaName, isSelf, null, metaInfo, isGpose)
                    {
                        Address = actor.Address,
                        ObjectIndex = actor.ObjectIndex,
                        GameObjectId = actor.GameObjectId
                    };
                    getActor = () => _characterHandler.ResolveActorOnFramework(entry);
                    _ipcManager.Penumbra.SetTemporaryModsOnFramework(Logger, applicationId, penumbraCollection, modPaths, metaInfo.Uploader.UID);
                    _ipcManager.Penumbra.SetManipulationDataOnFramework(Logger, applicationId, penumbraCollection, manipData ?? string.Empty);

                    return true;
                }, token).ConfigureAwait(false);
                if (!present)
                {
                    return;
                }
                var readyTimer = System.Diagnostics.Stopwatch.StartNew();
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var state = await _dalamudUtilService.RunOnFrameworkThread(() =>
                    {
                        var actor = getActor();

                        return actor == null ? DrawState.Missing : _dalamudUtilService.GetCharacterDrawStateFromFramework(actor.Address).State;
                    }, token).ConfigureAwait(false);
                    if (state == DrawState.Ready)
                    {
                        break;
                    }
                    if (state == DrawState.Missing || readyTimer.ElapsedMilliseconds >= 15000)
                    {
                        return;
                    }
                    await Task.Delay(100, token).ConfigureAwait(false);
                }
                DataApplicationProgress = "Applying Glamourer and redrawing Character";
                if (!string.IsNullOrEmpty(glamourerData))
                {
                    present = await _dalamudUtilService.RunOnFrameworkThread(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        var actor = getActor();
                        if (actor == null)
                        {
                            return false;
                        }
                        entry!.GlamourerApplied = _ipcManager.Glamourer.ApplyAllOnFramework(actor.ObjectIndex, glamourerData, applicationId);

                        return true;
                    }, token).ConfigureAwait(false);
                    if (!present)
                    {
                        return;
                    }
                    await Task.Delay(20, token).ConfigureAwait(false);
                    var glamourerTimer = System.Diagnostics.Stopwatch.StartNew();
                    while (glamourerTimer.ElapsedMilliseconds < 3000)
                    {
                        token.ThrowIfCancellationRequested();
                        var state = await _dalamudUtilService.RunOnFrameworkThread(() =>
                        {
                            var actor = getActor();

                            return actor == null ? DrawState.Missing : _dalamudUtilService.GetCharacterDrawStateFromFramework(actor.Address).State;
                        }, token).ConfigureAwait(false);
                        if (state != DrawState.Loading)
                        {
                            break;
                        }
                        await Task.Delay(100, token).ConfigureAwait(false);
                    }
                }
                present = await _dalamudUtilService.RunOnFrameworkThread(() =>
                {
                    token.ThrowIfCancellationRequested();
                    var actor = getActor();
                    if (actor == null)
                    {
                        return false;
                    }
                    _ipcManager.Penumbra.RedrawOnFramework(Logger, applicationId, actor.Address);

                    return true;
                }, token).ConfigureAwait(false);
                if (!present)
                {
                    return;
                }
                await Task.Delay(20, token).ConfigureAwait(false);
                var timer = System.Diagnostics.Stopwatch.StartNew();
                while (timer.ElapsedMilliseconds < 5000)
                {
                    token.ThrowIfCancellationRequested();
                    var state = await _dalamudUtilService.RunOnFrameworkThread(() =>
                    {
                        var actor = getActor();

                        return actor == null ? DrawState.Missing
                            : _dalamudUtilService.GetCharacterDrawStateFromFramework(actor.Address).State;
                    }, token).ConfigureAwait(false);
                    if (state != DrawState.Loading)
                    {
                        break;
                    }
                    await Task.Delay(100, token).ConfigureAwait(false);
                }
                DataApplicationProgress = "Applying Customize+ data";
                present = await _dalamudUtilService.RunOnFrameworkThread(() =>
                {
                    var actor = getActor();
                    if (_ipcManager.Penumbra.RemoveTemporaryCollectionOnFramework(Logger, applicationId, penumbraCollection))
                        penumbraCollection = Guid.Empty;
                    if (actor == null)
                    {
                        return false;
                    }
                    var profile = _ipcManager.CustomizePlus.SetBodyScaleOnFramework(actor.ObjectIndex, decodedScale);
                    if (profile.HasValue && profile != Guid.Empty)
                        entry = entry! with { CustomizePlus = profile };

                    return true;
                }, token).ConfigureAwait(false);
                if (!present)
                {
                    return;
                }
            }
            finally
            {
                if (penumbraCollection != Guid.Empty)
                {
                    await _dalamudUtilService.RunCleanupAsync(() =>
                    {
                        if (!_dalamudUtilService.IsGameUnloading && _dalamudUtilService.IsOnFrameworkThread
                            && !_ipcManager.Penumbra.RemoveTemporaryCollectionOnFramework(Logger, applicationId, penumbraCollection))
                            Logger.LogWarning("Could not remove temporary collection {collection} for {name}", penumbraCollection, charaName);
                    }).ConfigureAwait(false);
                }
            }
            if (autoRevert)
            {
                Logger.LogTrace("[{appId}] Starting wait for auto revert", applicationId);
                int i = 15;
                while (i > 0)
                {
                    DataApplicationProgress = $"All data applied. Reverting automatically in {i} seconds.";
                    await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                    i--;
                }
            }
            else
            {
                Logger.LogTrace("[{appId}] Adding {name} to handled objects", applicationId, charaName);
                _characterHandler.AddHandledChara(entry!);
                succeeded = true;
            }
        }
        finally
        {
            if (token.IsCancellationRequested)
            {
                DataApplicationProgress = "Application aborted. Reverting Character...";
            }
            else if (autoRevert)
            {
                DataApplicationProgress = "Application finished. Reverting Character...";
            }
            if (entry != null && !succeeded)
            {
                await _characterHandler.RevertCharaAsync(entry).ConfigureAwait(false);
            }
            if (!_dalamudUtilService.IsInGpose)
            {
                Mediator.Publish(new HaltCharaDataCreation(Resume: true));
            }
            if (_configService.Current.FavoriteCodes.TryGetValue(metaInfo.Uploader.UID + ":" + metaInfo.Id, out var favorite) && favorite != null)
            {
                favorite.LastDownloaded = DateTime.UtcNow;
                _configService.Save();
            }
            DataApplicationTask = null;
            DataApplicationProgress = string.Empty;
        }
    }

    private async Task CharaUpdateAsync(CharaDataExtendedUpdateDto updateDto)
    {
        Logger.LogDebug("Uploading Chara Data to Server");
        var baseUpdateDto = updateDto.BaseDto;
        if (baseUpdateDto.FileGamePaths != null)
        {
            Logger.LogDebug("Detected file path changes, starting file upload");

            UploadTask = UploadFiles(baseUpdateDto.FileGamePaths);
            var result = await UploadTask.ConfigureAwait(false);
            if (!result.Success)
            {
                return;
            }
        }

        Logger.LogDebug("Pushing update dto to server: {data}", baseUpdateDto);

        var res = await _apiController.CharaDataUpdate(baseUpdateDto).ConfigureAwait(false);
        await AddOrUpdateDto(res).ConfigureAwait(false);
    }

    private async Task DownloadAndAplyDataAsync(string charaName, CharaDataDownloadDto charaDataDownloadDto, CharaDataMetaInfoDto metaInfo,
        CompressedAlternateUsage compressedAlternateUsage, bool autoRevert = true, Func<ICharacter?>? getActor = null, bool gposeTarget = false)
    {
        _dalamudUtilService.ApplicationStopping.ThrowIfCancellationRequested();
        _applicationCts = _applicationCts.CancelRecreate();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_applicationCts.Token, _dalamudUtilService.ApplicationStopping);
        var token = linked.Token;
        bool isGpose = gposeTarget || _dalamudUtilService.IsInGpose;
        getActor ??= isGpose
            ? () => _dalamudUtilService.GetGposeCharacterFromObjectTableByName(charaName)
            : () => _dalamudUtilService.GetCharacterFromObjectTableByName(charaName);
        var isSelf = await _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            var actor = getActor();

            return actor == null ? (bool?)null : string.Equals(_dalamudUtilService.GetPlayerName(), actor.Name.ToString(), StringComparison.Ordinal);
        }, token).ConfigureAwait(false);
        if (isSelf == null)
        {
            return;
        }
        var applicationId = Guid.NewGuid();
        DataApplicationProgress = "Checking local files";
        _fileHandler.ComputeMissingFiles(charaDataDownloadDto, compressedAlternateUsage, out var modPaths, out var missingFiles);
        if (missingFiles.Any())
        {
            try
            {
                DataApplicationProgress = "Downloading Missing Files. Please be patient.";
                await _fileHandler.DownloadFilesAsync(charaName, missingFiles, modPaths, compressedAlternateUsage, token).ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                DataApplicationProgress = "Failed to download one or more files. Aborting.";
                DataApplicationTask = null;

                return;
            }
            catch (OperationCanceledException)
            {
                DataApplicationProgress = "Application aborted.";
                DataApplicationTask = null;

                return;
            }
        }
        if (!_dalamudUtilService.IsInGpose)
        {
            Mediator.Publish(new HaltCharaDataCreation());
        }
        var extendedMetaInfo = await CacheData(metaInfo).ConfigureAwait(false);
        await ApplyDataAsync(applicationId, charaName, getActor, isSelf.Value, isGpose, autoRevert, extendedMetaInfo, modPaths,
            charaDataDownloadDto.ManipulationData, charaDataDownloadDto.GlamourerData, charaDataDownloadDto.CustomizeData, token).ConfigureAwait(false);
    }

    public async Task<(string Result, bool Success)> UploadFiles(List<GamePathEntry> missingFileList, Func<Task>? postUpload = null)
    {
        UploadProgress = new ValueProgress<string>();
        try
        {
            _uploadCts = _uploadCts.CancelRecreate();
            var missingFiles = await _fileHandler.UploadFiles([.. missingFileList.Select(k => k.HashOrFileSwap)], UploadProgress, _uploadCts.Token).ConfigureAwait(false);
            if (missingFiles.Any())
            {
                Logger.LogInformation("Failed to upload {files}", string.Join(", ", missingFiles));
                return ($"Upload failed: {missingFiles.Count} missing or forbidden to upload local files.", false);
            }

            if (postUpload != null)
                await postUpload.Invoke().ConfigureAwait(false);

            return ("Upload sucessful", true);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during upload");
            if (ex is OperationCanceledException)
            {
                return ("Upload Cancelled", false);
            }
            return ("Error in upload, see log for more details", false);
        }
        finally
        {
            UiBlockingComputation = null;
        }
    }

    public void RevertChara(HandledCharaDataEntry? handled)
    {
        UiBlockingComputation = _characterHandler.RevertHandledChara(handled);
    }

    internal void RemoveChara(string handledActor)
    {
        if (string.IsNullOrEmpty(handledActor))
        {
            return;
        }
        UiBlockingComputation = Task.Run(async () =>
        {
            await _characterHandler.RevertHandledChara(handledActor, true).ConfigureAwait(false);
            await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                var character = _dalamudUtilService.GetGposeCharacterFromObjectTableByName(handledActor);
                if (character != null)
                {
                    _ipcManager.Brio.DespawnActor(character);
                }
            }, _dalamudUtilService.ApplicationStopping).ConfigureAwait(false);
        });
    }
}
