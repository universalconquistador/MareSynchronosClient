using K4os.Compression.LZ4.Legacy;
using MareSynchronos.API.Data;
using MareSynchronos.API.Dto.Files;
using MareSynchronos.API.Routes;
using MareSynchronos.FileCache;
using MareSynchronos.MareConfiguration;
using MareSynchronos.Services.Events;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.Configuration;
using MareSynchronos.UI;
using MareSynchronos.Utils;
using MareSynchronos.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace MareSynchronos.WebAPI.Files;

public sealed class FileUploadManager : DisposableMediatorSubscriberBase
{
    private readonly FileCacheManager _fileDbManager;
    private readonly MareConfigService _mareConfigService;
    private readonly FileTransferOrchestrator _orchestrator;
    private readonly ServerConfigurationManager _serverManager;
    private readonly ConcurrentDictionary<string, DateTime> _verifiedUploadedHashes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _hashesThatAreReportedFileSizeTooLarge = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, UploadFileTransfer> _pendingUploads = new(StringComparer.Ordinal);
    private CancellationTokenSource? _uploadCancellationTokenSource = new();

    public FileUploadManager(ILogger<FileUploadManager> logger, MareMediator mediator,
        MareConfigService mareConfigService,
        FileTransferOrchestrator orchestrator,
        FileCacheManager fileDbManager,
        ServerConfigurationManager serverManager) : base(logger, mediator)
    {
        _mareConfigService = mareConfigService;
        _orchestrator = orchestrator;
        _fileDbManager = fileDbManager;
        _serverManager = serverManager;

        Mediator.Subscribe<DisconnectedMessage>(this, (msg) =>
        {
            Logger.LogDebug("Disconnected from service - cancelling any uploads.");
            Reset();
        });
        Mediator.Subscribe<ZoneSwitchStartMessage>(this, (msg) =>
        {
            Logger.LogDebug("Changing zones - cancelling any uploads.");
            CancelUpload();
        });
    }

    public bool IsUploading => CurrentUploadCount > 0;
    public List<FileTransfer> CurrentUploadList
    {
        get
        {
            return new List<FileTransfer>(_pendingUploads.Values);
        }
    }

    public int CurrentUploadCount
    {
        get
        {
            return _pendingUploads.Count;
        }
    }

    public bool CancelUpload()
    {
        _uploadCancellationTokenSource?.Cancel();
        foreach (var upload in _pendingUploads.Values)
        {
            upload.Cancel();
            _pendingUploads.TryRemove(new KeyValuePair<string, UploadFileTransfer>(upload.Hash, upload));
        }

        return false;
    }

    public void SkipUnstartedFiles()
    {
        foreach (var upload in _pendingUploads.Values)
        {
            upload.Skip = true;
            if (!upload.Started)
            {
                _pendingUploads.TryRemove(new KeyValuePair<string, UploadFileTransfer>(upload.Hash, upload));
            }
        }
    }

    public async Task DeleteAllFiles()
    {
        if (!_orchestrator.IsInitialized) throw new InvalidOperationException("FileTransferManager is not initialized");

        await _orchestrator.SendRequestAsync(HttpMethod.Post, MareFiles.ServerFilesDeleteAllFullPath(_orchestrator.FilesCdnUri!)).ConfigureAwait(false);
    }

    public async Task<List<string>> UploadStreams(List<Stream> streamsToUpload, List<string> extensions, IProgress<string> progress, int fileStoreId = 0, CancellationToken? ct = null)
    {
        string[] hashes = new string[streamsToUpload.Count];

        // Compute the hash of each stream
        progress.Report($"Hashing {streamsToUpload.Count} mod files...");
        await Parallel.ForAsync(0, streamsToUpload.Count, new ParallelOptions() { CancellationToken = ct ?? default }, async (i, token) =>
        {
            hashes[i] = await Crypto.GetStreamHashAsync(streamsToUpload[i], token).ConfigureAwait(false);
        }).ConfigureAwait(false);

        // Check which files the server doesn't have
        progress.Report("Checking which files need uploading...");
        var hashToExtension = hashes.Zip(extensions).DistinctBy(pair => pair.First).ToDictionary();
        var filesToUpload = await FilesSend(hashes.ToList(), new(), hashToExtension, fileStoreId, ct ?? default).ConfigureAwait(false);

        if (filesToUpload.Count > 0)
        {
            progress.Report("Uploading files...");
            var hashToStream = hashes.Zip(streamsToUpload).DistinctBy(pair => pair.First).ToDictionary();

            int uploadedCount = 0;
            await Parallel.ForEachAsync(filesToUpload, async (pair, token) =>
            {
                var hash = pair.Hash;
                using (ProfiledScope.BeginLoggedScope(Logger, "UploadStreams() waiting for slot for " + hash))
                {
                    await _orchestrator.WaitForUploadSlotAsync(token).ConfigureAwait(false);
                }

                // We could compress all at once before waiting for the parallel upload slot, but might as well stagger compression
                // just to avoid any possible CPU hitch from trying to compress too many files at once.
                Logger.LogDebug("[{hash}] Compressing", hash);
                byte[] compressedData;
                using (ProfiledScope.BeginLoggedScope(Logger, "UploadStreams() compressing " + hash))
                {
                    byte[] uncompressedData;
                    var stream = hashToStream[hash];
                    if (stream is MemoryStream memoryStream)
                    {
                        uncompressedData = memoryStream.GetBuffer();
                    }
                    else
                    {
                        uncompressedData = new byte[stream.Length];
                        stream.Position = 0;

                        int start = 0;
                        while (start < stream.Length)
                        {
                            var amountRead = await stream.ReadAsync(uncompressedData.AsMemory().Slice(start)).ConfigureAwait(false);
                            if (amountRead == 0)
                            {
                                break;
                            }
                            start += amountRead;
                        }
                    }

                    compressedData = LZ4Wrapper.WrapHC(uncompressedData, 0, (int)stream.Length);
                }

                Logger.LogDebug("[{hash}] Starting upload", hash);
                using (ProfiledScope.BeginLoggedScope(Logger, "UploadStreams() uploading " + hash))
                {
                    await UploadFile(compressedData, hash, hashToExtension[hash], false, fileStoreId, token).ConfigureAwait(false);
                }
                _orchestrator.ReleaseUploadSlot();
                var newUploadedCount = Interlocked.Increment(ref uploadedCount);
                progress.Report($"Uploaded {newUploadedCount} of {hashToStream.Count}");

            }).ConfigureAwait(false);
        }
        else
        {
            progress.Report("All files already on the server.");
        }

        return hashes.ToList();
    }


    // Returns the hashes of any files that could not be uploaded (e.g. forbidden or somehow not on the client), as well as a count of files that successfully uploaded
    public async Task<(List<string> Failed, int ActuallyUploaded)> UploadFiles(List<string> hashesToUpload, IProgress<string> progress, int fileStoreId = 0, CancellationToken? ct = null)
    {
        List<string> failed = [];
        List<string> allowedHashes = [];

        foreach (var hash in hashesToUpload)
        {
            if (fileStoreId == 0 && _hashesThatAreReportedFileSizeTooLarge.ContainsKey(hash))
            {
                failed.Add(hash);
            }
            else
            {
                allowedHashes.Add(hash);
            }
        }

        hashesToUpload = allowedHashes;
        if (hashesToUpload.Count == 0)
        {
            return (failed.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), 0);
        }

        var dups = hashesToUpload
            .GroupBy(h => h, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key} x{g.Count()}")
            .ToList();

        if (dups.Count > 0)
            Logger.LogDebug("UploadFiles received duplicate hashes: {dups}", string.Join(", ", dups));

        var fileCachesByHash = (await _fileDbManager.GetFirstFileCacheEntitiesByHashes(hashesToUpload
            .Distinct(StringComparer.Ordinal), ct ?? CancellationToken.None)
            .ConfigureAwait(false)).Values
            .Where(cache => cache != null).
            ToDictionary(cache => cache!.Hash, cache => cache!, StringComparer.Ordinal);
        // deal with duplicate hashes for .ToDictionary()
        var hashesToExtensions = fileCachesByHash.ToDictionary(entry => entry.Key, entry => Path.GetExtension(entry.Value.FilePathWithinFileStore), StringComparer.Ordinal);

        var filesPresentLocally = hashesToExtensions.Keys.ToHashSet(StringComparer.Ordinal);
        var locallyMissingFiles = hashesToUpload.Except(filesPresentLocally, StringComparer.Ordinal).ToList();
        if (locallyMissingFiles.Any())
        {
            failed.AddRange(locallyMissingFiles);
        }

        progress.Report($"Starting parallel upload for {filesPresentLocally.Count} files");

        var actuallyUploaded = 0;

        using (ProfiledScope.BeginLoggedScope(Logger, "UploadFiles() parallel upload"))
        {
            var filesToUpload = await FilesSend([.. filesPresentLocally], [], hashesToExtensions, fileStoreId, ct ?? CancellationToken.None).ConfigureAwait(false);

            failed.AddRange(filesToUpload.Where(f => f.IsForbidden).Select(f => f.Hash));
            var allowed = filesToUpload.Where(f => !f.IsForbidden).ToList();
            var uploadFailures = new ConcurrentBag<string>();

            if (allowed.Count > 0)
            {
                var uploadTask = Parallel.ForEachAsync(allowed, new ParallelOptions()
                {
                    MaxDegreeOfParallelism = allowed.Count,
                    CancellationToken = ct ?? CancellationToken.None,
                },
                async (fileToUpload, token) =>
                {
                    using (ProfiledScope.BeginLoggedScope(Logger, "UploadFiles() waiting for slot for " + fileToUpload.Hash))
                    {
                        await _orchestrator.WaitForUploadSlotAsync(token).ConfigureAwait(false);
                    }

                    try
                    {
                        Logger.LogDebug("[{hash}] Compressing", fileToUpload.Hash);
                        (string, byte[]) compressedData;
                        using (ProfiledScope.BeginLoggedScope(Logger, "UploadFiles() compressing " + fileToUpload.Hash))
                        {
                            compressedData = await _fileDbManager.GetCompressedFileData(fileToUpload.Hash, token).ConfigureAwait(false);
                        }

                        var filename = fileCachesByHash[compressedData.Item1].ResolvedFilepath;
                        Logger.LogDebug("[{hash}] Starting upload for {filePath}", compressedData.Item1, filename);
                        using (ProfiledScope.BeginLoggedScope(Logger, "UploadFiles() uploading " + fileToUpload.Hash))
                        {
                            if (!await UploadFile(compressedData.Item2, fileToUpload.Hash, Path.GetExtension(filename), false, fileStoreId, token).ConfigureAwait(false))
                                uploadFailures.Add(fileToUpload.Hash);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Logger.LogWarning(ex, "[{hash}] Could not prepare file for upload", fileToUpload.Hash);
                        uploadFailures.Add(fileToUpload.Hash);
                    }
                    finally
                    {
                        _orchestrator.ReleaseUploadSlot();
                    }
                });

                await uploadTask.ConfigureAwait(false);
            }

            actuallyUploaded = allowed.Count - uploadFailures.Count;
            failed.AddRange(uploadFailures);
        }

        failed.AddRange(hashesToUpload.Where(hash => fileStoreId == 0 && _hashesThatAreReportedFileSizeTooLarge.ContainsKey(hash)));

        return (failed.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), actuallyUploaded);
    }

    public async Task<CharacterData> UploadFiles(CharacterData data, List<UserData> visiblePlayers)
    {
        //SkipUnstartedFiles();

        //_uploadCancellationTokenSource = new CancellationTokenSource();
        _uploadCancellationTokenSource = _uploadCancellationTokenSource.CancelRecreate();
        var uploadToken = _uploadCancellationTokenSource.Token;
        Logger.LogDebug("Sending Character data {hash} to service {url}", data.DataHash.Value, _serverManager.CurrentApiUrl);

        HashSet<string> unverifiedUploads = GetUnverifiedFiles(data);
        HashSet<string> failedUploads = new(StringComparer.OrdinalIgnoreCase);
        if (unverifiedUploads.Any())
        {
            failedUploads = await UploadUnverifiedFiles(unverifiedUploads, visiblePlayers, 0, uploadToken).ConfigureAwait(false);
            Logger.LogDebug("Upload processing complete for {hash}, failed files: {count}", data.DataHash.Value, failedUploads.Count);
        }

        uploadToken.ThrowIfCancellationRequested();
        HashSet<string>? rejected = null;
        foreach (var kvp in data.FileReplacements)
        {
            kvp.Value.RemoveAll(file =>
            {
                bool replacement = string.IsNullOrWhiteSpace(file.FileSwapPath);
                if ((replacement && _hashesThatAreReportedFileSizeTooLarge.ContainsKey(file.Hash))
                    || _orchestrator.ForbiddenTransfers.Exists(f => string.Equals(f.Hash, file.Hash, StringComparison.OrdinalIgnoreCase)))
                {
                    (rejected ??= new(StringComparer.OrdinalIgnoreCase)).Add(file.Hash);

                    return true;
                }

                return replacement && failedUploads.Contains(file.Hash);
            });
        }

        if (rejected != null)
        {
            failedUploads.ExceptWith(rejected);
            string message = $"The service rejected {rejected.Count} {(rejected.Count == 1 ? "file" : "files")} from your character data.";
            Mediator.Publish(new EventMessage(new Event(nameof(FileUploadManager), EventSeverity.Warning, message), Coalesce: true));
        }
        if (failedUploads.Count > 0)
        {
            string message = $"{failedUploads.Count} {(failedUploads.Count == 1 ? "file" : "files")} could not be uploaded.";
            Mediator.Publish(new EventMessage(new Event(nameof(FileUploadManager), EventSeverity.Warning, message), Coalesce: true));
        }

        return data;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Reset();
    }

    private async Task<List<UploadFileDto>> FilesSend(List<string> hashes, List<string> uids, Dictionary<string, string> extensions, int fileStoreId = 0, CancellationToken ct = default)
    {
        if (fileStoreId == 0)
        {
            ct.ThrowIfCancellationRequested();
            hashes.RemoveAll(hash => _hashesThatAreReportedFileSizeTooLarge.ContainsKey(hash));
            if (hashes.Count == 0)
            {
                return [];
            }
        }

        if (!_orchestrator.IsInitialized)
        {
            throw new InvalidOperationException("FileTransferManager is not initialized");
        }

        FilesSendDto filesSendDto = new()
        {
            FileHashes = hashes,
            UIDs = uids,
            FilenameExtensions = extensions,
        };

        Logger.LogDebug("FilesSend with hashes: \n{hashes}\n, extensions: \n{extensions}", string.Join(',', hashes), System.Text.Json.JsonSerializer.Serialize(extensions, System.Text.Json.JsonSerializerOptions.Web));

        using var response = await _orchestrator.SendRequestAsync(HttpMethod.Post, MareFiles.ServerFilesFilesSendFullPath(_orchestrator.FilesCdnUri!, fileStoreId), filesSendDto, ct).ConfigureAwait(false);
        if (fileStoreId == 0)
        {
            response.EnsureSuccessStatusCode();
        }

        var filesToUpload = await response.Content.ReadFromJsonAsync<List<UploadFileDto>>(cancellationToken: ct).ConfigureAwait(false);
        if (fileStoreId == 0 && filesToUpload == null)
        {
            throw new InvalidDataException("The server returned a null file-upload plan.");
        }

        return filesToUpload ?? [];
    }

    private HashSet<string> GetUnverifiedFiles(CharacterData data)
    {
        HashSet<string> unverifiedUploadHashes = new(StringComparer.Ordinal);
        foreach (var item in data.FileReplacements.SelectMany(c => c.Value)
            .Where(f => string.IsNullOrEmpty(f.FileSwapPath) && !string.IsNullOrWhiteSpace(f.Hash))
            .Select(f => f.Hash).Distinct(StringComparer.Ordinal))
        {
            if (_hashesThatAreReportedFileSizeTooLarge.ContainsKey(item))
            {
                Logger.LogWarning("File hash {hash} was reported too large by the server and will not be checked nor uploaded again.", item);
                continue;
            }

            if (!_verifiedUploadedHashes.TryGetValue(item, out var verifiedTime))
            {
                verifiedTime = DateTime.MinValue;
            }

            if (verifiedTime < DateTime.UtcNow.Subtract(TimeSpan.FromMinutes(10)) && !_orchestrator.ForbiddenTransfers.Exists(f => string.Equals(f.Hash, item, StringComparison.OrdinalIgnoreCase)))
            {
                Logger.LogTrace("Verifying {item}, last verified: {date}", item, verifiedTime);
                unverifiedUploadHashes.Add(item);
            }
        }

        return unverifiedUploadHashes;
    }

    private void Reset()
    {
        _uploadCancellationTokenSource?.Cancel();
        _uploadCancellationTokenSource?.Dispose();
        _uploadCancellationTokenSource = null;

        foreach (var transfer in _pendingUploads.Values)
        {
            transfer.Cancel();
            _pendingUploads.TryRemove(new KeyValuePair<string, UploadFileTransfer>(transfer.Hash, transfer));
        }

        _verifiedUploadedHashes.Clear();
    }

    /// <summary>False when the file did not make it to the server, so callers can report it as failed.</summary>
    private async Task<bool> UploadFile(byte[] compressedFile, string fileHash, string filenameExtension, bool postProgress, int fileStoreId, CancellationToken uploadToken)
    {
        if (!_orchestrator.IsInitialized) throw new InvalidOperationException("FileTransferManager is not initialized");

        Logger.LogDebug("[{hash}] Uploading {size}", fileHash, UiSharedService.ByteToString(compressedFile.Length));

        if (uploadToken.IsCancellationRequested || (fileStoreId == 0 && _hashesThatAreReportedFileSizeTooLarge.ContainsKey(fileHash))) return false;

        try
        {
            await UploadFileStream(compressedFile, fileHash, filenameExtension, postProgress, fileStoreId, uploadToken).ConfigureAwait(false);
            _verifiedUploadedHashes[fileHash] = DateTime.UtcNow;

            return true;
        }
        catch (Exception ex)
        {
            if (fileStoreId == 0)
            {
                _verifiedUploadedHashes.TryRemove(fileHash, out _);
            }

            if (ex is not OperationCanceledException)
            {
                Logger.LogWarning(ex, "[{hash}] Error during file upload", fileHash);
            }
            else if (uploadToken.IsCancellationRequested)
            {
                Logger.LogDebug("[{hash}] File upload cancelled", fileHash);
            }
            else
            {
                Logger.LogWarning("[{hash}] File upload cancelled or timed out", fileHash);
            }

            return false;
        }
    }

    private async Task UploadFileStream(byte[] compressedFile, string fileHash, string filenameExtension, bool postProgress, int fileStoreId, CancellationToken uploadToken)
    {
        var maxUploadTimeMinues = _mareConfigService.Current.MaxUploadTimeMinutes;
        using CancellationTokenSource cancelToken = new CancellationTokenSource();
        using CancellationTokenSource combinedCts = CancellationTokenSource.CreateLinkedTokenSource(cancelToken.Token, uploadToken);
        var combinedToken = combinedCts.Token;
        cancelToken.CancelAfter(TimeSpan.FromMinutes(maxUploadTimeMinues)); // the caller of UploadFileStream catches the cancellation

        using var ms = new MemoryStream(compressedFile);

        Progress<UploadProgress>? prog = !postProgress ? null : new((prog) =>
        {
            try
            {
                if (_pendingUploads.TryGetValue(fileHash, out var upload))
                {
                    upload.Transferred = prog.Uploaded;
                }
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "[{hash}] Could not set upload progress", fileHash);
            }
        });

        var streamContent = new ProgressableStreamContent(ms, _mareConfigService, prog);
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var response = await _orchestrator.SendRequestStreamAsync(HttpMethod.Post, MareFiles.ServerFilesUploadFullPath(_orchestrator.FilesCdnUri!, fileHash, _orchestrator.TimeZoneUtcOffsetMinutes, filenameExtension, fileStoreId), streamContent, combinedToken).ConfigureAwait(false);
        Logger.LogDebug("[{hash}] Upload Status: {status}", fileHash, response.StatusCode);

        if (response.StatusCode == System.Net.HttpStatusCode.RequestEntityTooLarge)
        {
            _hashesThatAreReportedFileSizeTooLarge.TryAdd(fileHash, 0);
            Mediator.Publish(new NotificationMessage("File Upload Error", $"The server reported the file hash {fileHash} exceeded the upload limit of 300 MiB.", MareConfiguration.Models.NotificationType.Error));
            Logger.LogError("The server reported the file hash {hash} exceeded the upload limit of 300 MiB.", fileHash);
        }
        if (fileStoreId == 0)
        {
            if (!response.IsSuccessStatusCode)
            {
                var responseBody = await response.Content.ReadAsStringAsync(combinedToken).ConfigureAwait(false);
                Logger.LogWarning("[{hash}] Upload rejected with HTTP status: {status}, compressed size: {size} bytes, response: {response}",
                    fileHash, (int)response.StatusCode, compressedFile.LongLength, responseBody.Length);
            }
            response.EnsureSuccessStatusCode();
        }
        else if (response.StatusCode == System.Net.HttpStatusCode.RequestEntityTooLarge)
        {
            throw new InvalidDataException($"The server reported the file hash {fileHash} exceeded the upload limit of 300 MiB.");
        }
    }

    private async Task PerformUpload(UploadFileTransfer transfer, int fileStoreId, CancellationToken token)
    {
        using (ProfiledScope.BeginLoggedScope(Logger, "UploadUnverifiedFiles() waiting for slot for " + transfer.Hash))
        {
            try
            {
                await _orchestrator.WaitForUploadSlotAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException && token.IsCancellationRequested)
                {
                    Logger.LogDebug("UploadUnverifiedFiles() wait for slot cancelled for {hash}", transfer.Hash);
                }
                else
                {
                    Logger.LogError(ex, "UploadUnverifiedFiles() wait for slot encountered exception for {hash}", transfer.Hash);
                }
                _pendingUploads.TryRemove(new KeyValuePair<string, UploadFileTransfer>(transfer.Hash, transfer));
                throw;
            }
        }

        try
        {
            if (transfer.Skip)
            {
                Logger.LogDebug("[{hash}] Skipping compression and upload", transfer.Hash);
                throw new OperationCanceledException($"Upload of hash: {transfer.Hash} was skipped", token);
            }

            transfer.Started = true;

            // We could compress all at once before waiting for the parallel upload slot, but might as well stagger compression
            // just to avoid any possible CPU hitch from trying to compress too many files at once.
            (string, byte[]) compressedData;
            using (ProfiledScope.BeginLoggedScope(Logger, "UploadUnverifiedFiles() compressing " + transfer.Hash))
            {
                compressedData = await _fileDbManager.GetCompressedFileData(transfer.Hash, token).ConfigureAwait(false);
            }

            transfer.Total = compressedData.Item2.Length;
            var filename = transfer.LocalFile;
            Logger.LogDebug("[{hash}] Starting upload for {filePath}", compressedData.Item1, filename);
            using (ProfiledScope.BeginLoggedScope(Logger, "UploadUnverifiedFiles() uploading " + transfer.Hash))
            {
                if (!await UploadFile(compressedData.Item2, transfer.Hash, Path.GetExtension(filename), true, fileStoreId, token).ConfigureAwait(false))
                {
                    token.ThrowIfCancellationRequested();
                    throw new IOException($"Upload failed for hash: {transfer.Hash}");
                }
            }
        }
        finally
        {
            _orchestrator.ReleaseUploadSlot();

            _pendingUploads.TryRemove(new KeyValuePair<string, UploadFileTransfer>(transfer.Hash, transfer));
        }
    }

    private async Task<HashSet<string>> UploadUnverifiedFiles(HashSet<string> unverifiedUploadHashes, List<UserData> visiblePlayers, int fileStoreId, CancellationToken uploadToken)
    {
        ConcurrentDictionary<string, byte> failedUploads = new(StringComparer.OrdinalIgnoreCase);
        var fileCachesByHash = (await _fileDbManager.GetFirstFileCacheEntitiesByHashes(
            unverifiedUploadHashes, uploadToken).ConfigureAwait(false)).Values
            .Where(cache => cache != null)
            .ToDictionary(cache => cache!.Hash, cache => cache!, StringComparer.OrdinalIgnoreCase);
        foreach (var hash in unverifiedUploadHashes)
        {
            if (!fileCachesByHash.ContainsKey(hash))
            {
                failedUploads.TryAdd(hash, 0);
            }
        }
        var hashesToExtensions = fileCachesByHash.ToDictionary(entry => entry.Key, entry => Path.GetExtension(entry.Value.FilePathWithinFileStore), StringComparer.Ordinal);

        Logger.LogDebug("Verifying {count} files sequentially", hashesToExtensions.Count);

        //var filesToUpload = await FilesSend([.. hashesToExtensions.Keys], visiblePlayers.Select(p => p.UID).ToList(), hashesToExtensions, fileStoreId, uploadToken).ConfigureAwait(false);
        int maxRetries = 3;
        int retryDelayMs = 1000;
        List<UploadFileDto> filesToUpload;
        for (int retry = 0; ; retry++)
        {
            try
            {
                filesToUpload = await FilesSend([.. hashesToExtensions.Keys], visiblePlayers.Select(p => p.UID).ToList(), hashesToExtensions, fileStoreId, uploadToken).ConfigureAwait(false);

                break;
            }
            // we catch this exception 3 times before letting it fail up the call stack
            catch (Exception ex) when (retry < maxRetries && !uploadToken.IsCancellationRequested && (ex is HttpRequestException or HttpIOException or OperationCanceledException { InnerException: TimeoutException }))
            {
                Logger.LogError("FilesSend failed with reason: {reason} after {retries} retries", ex.Message, maxRetries);

                await Task.Delay(retryDelayMs, uploadToken).ConfigureAwait(false);
            }
        }
        var hashesNeedingUpload = filesToUpload.Where(f => !f.IsForbidden).Select(f => f.Hash).ToHashSet(StringComparer.Ordinal);
        if (hashesNeedingUpload.Count > 0)
        {
            Mediator.Publish(new EventMessage(new Event(nameof(FileUploadManager), EventSeverity.Informational,
                $"Uploading {hashesNeedingUpload.Count} {(hashesNeedingUpload.Count == 1 ? "file" : "files")}.")));
        }

        if (filesToUpload.Count > 0)
        {
            using (ProfiledScope.BeginLoggedScope(Logger, "UploadUnverifiedFiles() parallel v2 upload"))
            {
                var task = Parallel.ForEachAsync(filesToUpload.DistinctBy(f => f.Hash), new ParallelOptions()
                {
                    MaxDegreeOfParallelism = filesToUpload.Count,
                    CancellationToken = uploadToken,
                }, async (file, token) =>
                {
                    UploadFileTransfer? upload = null;
                    try
                    {
                        var fileCache = fileCachesByHash[file.Hash];
                        var total = fileCache.Size >= 0 ? fileCache.Size : new FileInfo(fileCache.ResolvedFilepath).Length;
                        upload = _pendingUploads.GetOrAdd(file.Hash, hash =>
                        {
                            var transfer = new UploadFileTransfer(file, token)
                            {
                                Total = total,
                                LocalFile = fileCache.ResolvedFilepath
                            };
                            if (file.IsForbidden)
                            {
                                if (_orchestrator.ForbiddenTransfers.TrueForAll(f => !string.Equals(f.Hash, file.Hash, StringComparison.Ordinal)))
                                {
                                    Logger.LogWarning("Attempted to upload a forbidden file: {hash}", file.Hash);
                                    _orchestrator.ForbiddenTransfers.Add(transfer);
                                }
                                _verifiedUploadedHashes[file.Hash] = DateTime.UtcNow;
                                transfer.CompletionTask = Task.CompletedTask;
                            }
                            else if (transfer.CanBeTransferred && !transfer.IsTransferred)
                            {
                                transfer.CompletionTask = PerformUpload(transfer, fileStoreId, transfer.CancellationToken);
                            }

                            return transfer;
                        });
                        //await upload.CompletionTask.WaitAsync(token).ConfigureAwait(false);
                        await upload.CompletionTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (uploadToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        failedUploads.TryAdd(file.Hash, 0);
                        _verifiedUploadedHashes.TryRemove(file.Hash, out _);
                        Logger.LogWarning(ex, "Hash: {hash} could not be uploaded and will be removed from user data", file.Hash);
                    }
                    finally
                    {
                        if (upload != null && (upload.CompletionTask == null || upload.CompletionTask.IsCompleted))
                        {
                            _pendingUploads.TryRemove(new KeyValuePair<string, UploadFileTransfer>(file.Hash, upload));
                        }
                    }
                });
                await task.ConfigureAwait(false);
            }
        }
        else
        {
            Logger.LogDebug("No files were scheduled for upload; unavailable files: {count}", failedUploads.Count);
        }

        int uploaded = hashesNeedingUpload.Count(hash => !failedUploads.ContainsKey(hash) && !_hashesThatAreReportedFileSizeTooLarge.ContainsKey(hash));
        if (uploaded > 0 && !uploadToken.IsCancellationRequested)
        {
            Mediator.Publish(new EventMessage(new Event(nameof(FileUploadManager), EventSeverity.Informational, $"Successfully uploaded {uploaded} {(uploaded == 1 ? "file" : "files")}.")));
        }

        var hashesNotNeedingUpload = unverifiedUploadHashes.Where(hash => !hashesNeedingUpload.Contains(hash) && !failedUploads.ContainsKey(hash) && !_hashesThatAreReportedFileSizeTooLarge.ContainsKey(hash)).ToList();
        Logger.LogDebug("Number of hashes already uploaded and verified: {num}", hashesNotNeedingUpload.Count);
        foreach (var hash in hashesNotNeedingUpload)
        {
            _verifiedUploadedHashes[hash] = DateTime.UtcNow;
            Logger.LogTrace("[{hash}] last verified now set to {time}", hash, DateTime.UtcNow);
        }

        return failedUploads.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}