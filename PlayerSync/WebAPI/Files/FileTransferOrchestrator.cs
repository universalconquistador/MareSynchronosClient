using MareSynchronos.API.Data;
using MareSynchronos.API.Dto.Files;
using MareSynchronos.API.Routes;
using MareSynchronos.MareConfiguration;
using MareSynchronos.Services.Mediator;
using MareSynchronos.WebAPI.Files.Models;
using MareSynchronos.WebAPI.SignalR;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace MareSynchronos.WebAPI.Files;

public class FileTransferOrchestrator : DisposableMediatorSubscriberBase
{
    private readonly HttpClientProvider _httpClientProvider;
    private readonly MareConfigService _mareConfig;
    private readonly TokenProvider _tokenProvider;
    private readonly object _runningDownloadsLock = new();
    private readonly ConcurrentDictionary<string, DownloadTask> _runningDownloads = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _hashesReportedError404 = new(StringComparer.OrdinalIgnoreCase);

    // Download slots
    private readonly object _semaphoreModificationLock = new();
    private int _availableDownloadSlots;
    private SemaphoreSlim _downloadSemaphore;
    private int CurrentlyUsedDownloadSlots => _availableDownloadSlots - _downloadSemaphore.CurrentCount;

    // Upload slots
    private readonly object _uploadModificationLock = new();
    private int _availableUploadSlots;
    private SemaphoreSlim _uploadSemaphore;
    private int CurrentlyUsedUploadSlots => _availableUploadSlots - _uploadSemaphore.CurrentCount;

    public FileTransferOrchestrator(ILogger<FileTransferOrchestrator> logger, MareConfigService mareConfig,
        MareMediator mediator, TokenProvider tokenProvider, HttpClientProvider httpClientProvider) : base(logger, mediator)
    {
        _mareConfig = mareConfig;
        _tokenProvider = tokenProvider;
        _httpClientProvider = httpClientProvider;

        _availableDownloadSlots = Math.Clamp(mareConfig.Current.ParallelDownloads, 1, 100);
        _downloadSemaphore = new(_availableDownloadSlots, _availableDownloadSlots);

        _availableUploadSlots = Math.Clamp(mareConfig.Current.ParallelUploads, 1, 100);
        // temp for now until a better config validation framework can be worked out
        if (_availableDownloadSlots != mareConfig.Current.ParallelDownloads || _availableUploadSlots != mareConfig.Current.ParallelUploads)
        {
            mareConfig.Current.ParallelDownloads = _availableDownloadSlots;
            mareConfig.Current.ParallelUploads = _availableUploadSlots;
            mareConfig.Save();
        }

        _uploadSemaphore = new(_availableUploadSlots, _availableUploadSlots);

        Mediator.Subscribe<ConnectedMessage>(this, (msg) =>
        {
            FilesCdnUri = msg.Connection.ServerInfo.FileServerAddress;
        });

        Mediator.Subscribe<DisconnectedMessage>(this, (msg) =>
        {
            FilesCdnUri = null;
        });
    }

    public Uri? FilesCdnUri { private set; get; }
    public List<FileTransfer> ForbiddenTransfers { get; } = [];
    public bool IsInitialized => FilesCdnUri != null;
    public HttpRequestHeaders DefaultRequestHeaders => _httpClientProvider.GetHttpClient().DefaultRequestHeaders;
    public int TimeZoneUtcOffsetMinutes
    {
        get
        {
            int result = LongitudinalRegion.FromLocalSystemTimeZone().UtcOffsetMinutes;

            if (_mareConfig.Current.OverrideCdnTimeZone)
            {
                var overrideTimeZoneId = _mareConfig.Current.OverrideCdnTimeZoneId;
                if (!string.IsNullOrEmpty(overrideTimeZoneId) && LongitudinalRegion.FromTimeZoneId(overrideTimeZoneId) is var region && region.HasValue)
                {
                    result = region.Value.UtcOffsetMinutes;
                }
                else
                {
                    result = 0;
                }
            }

            return result;
        }
    }

    public void ReleaseDownloadSlot()
    {
        try
        {
            _downloadSemaphore.Release();
            Mediator.Publish(new DownloadLimitChangedMessage());
        }
        catch (SemaphoreFullException)
        {
            // ignore
        }
    }

    public void ReleaseUploadSlot()
    {
        try
        {
            _uploadSemaphore.Release();
        }
        catch (SemaphoreFullException)
        {
            // ignore
        }
    }

    public bool TryAddHashReportedError404(string fileHash)
    {
        return _hashesReportedError404.TryAdd(fileHash, 0);
    }

    private sealed class DownloadTask()
    {
        public Task Task { get; set; } = null!;
        public Progress<long> Progress { get; set; } = null!;
        public DownloadStatus CurrentStatus { get; set; } = DownloadStatus.Initializing;
        public event Action<DownloadStatus>? StatusUpdated;

        public void RaiseStatusUpdated(DownloadStatus status)
        {
            StatusUpdated?.Invoke(status);
            CurrentStatus = status;
        }
    }

    /// <summary>
    /// Starts the given download function if none is currently running for the given hash, or just
    /// attaches the given callbacks to the existing download if one is already in progress for the hash.
    /// </summary>
    /// <param name="hash">The mod file's hash.</param>
    /// <param name="progressCallback">A callback that is invoked when bytes of the file are downloaded.</param>
    /// <param name="statusCallback">A callback that is invoked when the status of the file download changes.</param>
    /// <param name="downloadFunc">The function to actually perform the download.</param>
    /// <returns>A Task that can be used to wait for the download to complete.</returns>
    public Task GetOrStartDownloadTask(string hash, EventHandler<long> progressCallback, Action<DownloadStatus> statusCallback, Func<string, IProgress<long>, Action<DownloadStatus>, Task> downloadFunc)
    {
        DownloadTask result;
        bool joined;

        lock (_runningDownloadsLock)
        {
            if (_runningDownloads.TryGetValue(hash, out var active))
            {
                result = active;
                result.Progress.ProgressChanged += progressCallback;
                result.StatusUpdated += statusCallback;
                joined = true;
            }
            else
            {
                var progress = new Progress<long>(value => progressCallback.Invoke(null, value));
                result = new DownloadTask { Progress = progress };
                result.StatusUpdated += statusCallback;
                _runningDownloads.TryAdd(hash, result);
                result.Task = Task.Run(async () =>
                {
                    try
                    {
                        await downloadFunc.Invoke(hash, progress, status => result.RaiseStatusUpdated(status)).ConfigureAwait(false);
                    }
                    finally
                    {
                        lock (_runningDownloadsLock)
                        {
                            if (_runningDownloads.TryGetValue(hash, out var current) && ReferenceEquals(current, result))
                            {
                                _runningDownloads.TryRemove(hash, out _);
                            }
                        }
                    }
                });
                joined = false;
            }
        }

        if (joined)
        {
            Logger.LogDebug("Additional character waiting on {hash}", hash);
            statusCallback.Invoke(result.CurrentStatus);
        }

        return result.Task;
    }

    public async Task<List<DownloadFileDto>> FilesGetSizes(List<string> hashes, int storeId, CancellationToken ct)
    {
        int maxRetries = 3;
        int staggerSeconds = 4;
        int delayBySeconds = 1;
        var cdnUri = FilesCdnUri ?? throw new InvalidOperationException("FileTransferManager is not initialized");
        var requestUri = MareFiles.ServerFilesGetSizesFullPath(cdnUri, TimeZoneUtcOffsetMinutes, storeId);

        for (var retry = 0; ; retry++)
        {
            try
            {
                using var response = await SendRequestAsync(HttpMethod.Get, requestUri, hashes, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                return await response.Content.ReadFromJsonAsync<List<DownloadFileDto>>(cancellationToken: ct).ConfigureAwait(false) ?? [];
            }
            // catch 3 times then let it explode
            catch (HttpRequestException ex) when (retry < maxRetries && ex.StatusCode is null && !ct.IsCancellationRequested)
            {
                Logger.LogDebug("Retrying {method} {retry}/{maxRetries}", nameof(FilesGetSizes), retry + 1, maxRetries);
                await Task.Delay(TimeSpan.FromSeconds(delayBySeconds), ct).ConfigureAwait(false);
                delayBySeconds += staggerSeconds;
            }
        }
    }

    public async Task<HttpResponseMessage> SendRequestAsync(HttpMethod method, Uri uri,
        CancellationToken? ct = null, HttpCompletionOption httpCompletionOption = HttpCompletionOption.ResponseContentRead,
        bool withToken = true)
    {
        using var requestMessage = new HttpRequestMessage(method, uri);
        return await SendRequestInternalAsync(requestMessage, ct, httpCompletionOption, withToken).ConfigureAwait(false);
    }

    public async Task<HttpResponseMessage> SendRequestAsync<T>(HttpMethod method, Uri uri, T content, CancellationToken ct,
        bool withToken = true) where T : class
    {
        using var requestMessage = new HttpRequestMessage(method, uri);
        if (content is not ByteArrayContent)
            requestMessage.Content = JsonContent.Create(content);
        else
            requestMessage.Content = content as ByteArrayContent;
        return await SendRequestInternalAsync(requestMessage, ct, withToken: withToken).ConfigureAwait(false);
    }

    public async Task<HttpResponseMessage> SendRequestStreamAsync(HttpMethod method, Uri uri, ProgressableStreamContent content,
        CancellationToken ct, bool withToken = true)
    {
        using var requestMessage = new HttpRequestMessage(method, uri);
        requestMessage.Content = content;
        return await SendRequestInternalAsync(requestMessage, ct, withToken: withToken).ConfigureAwait(false);
    }

    public async Task WaitForDownloadSlotAsync(CancellationToken token)
    {
        lock (_semaphoreModificationLock)
        {
            if (_availableDownloadSlots != _mareConfig.Current.ParallelDownloads && _availableDownloadSlots == _downloadSemaphore.CurrentCount)
            {
                _availableDownloadSlots = _mareConfig.Current.ParallelDownloads;
                _downloadSemaphore = new(_availableDownloadSlots, _availableDownloadSlots);
            }
        }

        await _downloadSemaphore.WaitAsync(token).ConfigureAwait(false);
        Mediator.Publish(new DownloadLimitChangedMessage());
    }

    public long DownloadLimitPerSlot()
    {
        var limit = _mareConfig.Current.DownloadSpeedLimitInBytes;
        if (limit <= 0) return 0;
        limit = _mareConfig.Current.DownloadSpeedType switch
        {
            MareConfiguration.Models.DownloadSpeeds.Bps => limit,
            MareConfiguration.Models.DownloadSpeeds.KBps => limit * 1024,
            MareConfiguration.Models.DownloadSpeeds.MBps => limit * 1024 * 1024,
            _ => limit,
        };
        var currentUsedDlSlots = CurrentlyUsedDownloadSlots;
        var avaialble = _availableDownloadSlots;
        var currentCount = _downloadSemaphore.CurrentCount;
        var dividedLimit = limit / (currentUsedDlSlots == 0 ? 1 : currentUsedDlSlots);
        if (dividedLimit < 0)
        {
            Logger.LogWarning("Calculated Bandwidth Limit is negative, returning Infinity: {value}, CurrentlyUsedDownloadSlots is {currentSlots}, " +
                "DownloadSpeedLimit is {limit}, available slots: {avail}, current count: {count}", dividedLimit, currentUsedDlSlots, limit, avaialble, currentCount);
            return long.MaxValue;
        }
        return Math.Clamp(dividedLimit, 1, long.MaxValue);
    }

    public async Task WaitForUploadSlotAsync(CancellationToken token)
    {
        lock (_semaphoreModificationLock)
        {
            if (_availableUploadSlots != _mareConfig.Current.ParallelUploads && _availableUploadSlots == _uploadSemaphore.CurrentCount)
            {
                _availableUploadSlots = _mareConfig.Current.ParallelUploads;
                _uploadSemaphore = new(_availableUploadSlots, _availableUploadSlots);
            }
        }

        await _uploadSemaphore.WaitAsync(token).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendRequestInternalAsync(HttpRequestMessage requestMessage,
        CancellationToken? ct = null, HttpCompletionOption httpCompletionOption = HttpCompletionOption.ResponseContentRead, bool withToken = true)
    {
        if (withToken)
        {
            var token = await _tokenProvider.GetToken(ct.GetValueOrDefault()).ConfigureAwait(false);
            requestMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        else
        {
            requestMessage.Headers.Authorization = null;
        }

        if (requestMessage.Content != null && requestMessage.Content is not StreamContent && requestMessage.Content is not ByteArrayContent)
        {
            var content = await ((JsonContent)requestMessage.Content).ReadAsStringAsync().ConfigureAwait(false);
            Logger.LogDebug("Sending {method} to {uri} (Content: {content})", requestMessage.Method, requestMessage.RequestUri, content);
        }
        else
        {
            Logger.LogDebug("Sending {method} to {uri}", requestMessage.Method, requestMessage.RequestUri);
        }

        try
        {
            if (ct != null)
                return await _httpClientProvider.GetHttpClient().SendAsync(requestMessage, httpCompletionOption, ct.Value).ConfigureAwait(false);
            return await _httpClientProvider.GetHttpClient().SendAsync(requestMessage, httpCompletionOption).ConfigureAwait(false);
        }
        catch (TaskCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during SendRequestInternal for {uri}", requestMessage.RequestUri);
            throw;
        }
    }
}