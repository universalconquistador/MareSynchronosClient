using MareSynchronos.API.Data;
using MareSynchronos.FileCache;
using MareSynchronos.Interop;
using MareSynchronos.Interop.Meta;
using MareSynchronos.MareConfiguration;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services.Configuration;
using MareSynchronos.Services.Events;
using MareSynchronos.Services.Mediator;
using MareSynchronos.UI;
using MareSynchronos.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;
using PlayerSync.Api;
using System.Collections.Concurrent;

namespace MareSynchronos.Services;

public partial class PlayerPerformanceService
{
    private readonly FileCacheManager _fileCacheManager;
    private readonly XivDataAnalyzer _xivDataAnalyzer;
    private readonly ILogger<PlayerPerformanceService> _logger;
    private readonly MareMediator _mediator;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly PerformanceConfigurationManager _performanceConfigurationManager;
    private readonly ConcurrentDictionary<string, bool> _warnedForPlayers = new(StringComparer.Ordinal);

    public PlayerPerformanceService(ILogger<PlayerPerformanceService> logger, MareMediator mediator,
        PlayerPerformanceConfigService playerPerformanceConfigService, PerformanceConfigurationManager performanceConfigurationManager, FileCacheManager fileCacheManager,
        XivDataAnalyzer xivDataAnalyzer)
    {
        _logger = logger;
        _mediator = mediator;
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _performanceConfigurationManager = performanceConfigurationManager;
        _fileCacheManager = fileCacheManager;
        _xivDataAnalyzer = xivDataAnalyzer;
    }

    public async Task<string?> CheckBothThresholds(Pair pair, CharacterData charaData, bool filterInsteadOfPausing, CancellationToken cancellationToken)
    {
        var config = _playerPerformanceConfigService.Current;
        var exceededThreshold = await CheckVramUsageThresholds(pair, charaData, [], filterInsteadOfPausing, cancellationToken).ConfigureAwait(false)
            ?? await CheckTriangleUsageThresholds(pair, charaData, filterInsteadOfPausing, cancellationToken).ConfigureAwait(false);
        if (exceededThreshold != null)
        {
            return exceededThreshold;
        }

        if (_performanceConfigurationManager.HasOverride(PairOverrideList.AutoThresholdPausing, pair.UserData))
        {
            return null;
        }

        var vramUsage = pair.LastAppliedApproximateVRAMBytes;
        var triUsage = pair.LastAppliedDataTris;
        bool isPrefPerm = pair.UserPair.OwnPermissions.HasFlag(API.Data.Enum.UserPermissions.Sticky);
        bool exceedsTris = CheckForThreshold(config.WarnOnExceedingThresholds, config.TrisWarningThresholdThousands * 1000, triUsage, config.WarnOnPreferredPermissionsExceedingThresholds, isPrefPerm);
        bool exceedsVram = CheckForThreshold(config.WarnOnExceedingThresholds, config.VRAMSizeWarningThresholdMiB * 1024 * 1024, vramUsage, config.WarnOnPreferredPermissionsExceedingThresholds, isPrefPerm);

        if (_warnedForPlayers.TryGetValue(pair.UserData.UID, out bool hadWarning) && hadWarning)
        {
            _warnedForPlayers[pair.UserData.UID] = exceedsTris || exceedsVram;

            return null;
        }

        _warnedForPlayers[pair.UserData.UID] = exceedsTris || exceedsVram;

        if (exceedsVram)
        {
            _mediator.Publish(new EventMessage(new Event(pair.PlayerName, pair.UserData, nameof(PlayerPerformanceService), EventSeverity.Warning,
                $"Exceeds VRAM threshold: ({UiSharedService.ByteToString(vramUsage, addSuffix: true)}/{config.VRAMSizeWarningThresholdMiB} MiB)")));
        }

        if (exceedsTris)
        {
            _mediator.Publish(new EventMessage(new Event(pair.PlayerName, pair.UserData, nameof(PlayerPerformanceService), EventSeverity.Warning,
                $"Exceeds triangle threshold: ({triUsage}/{config.TrisAutoPauseThresholdThousands * 1000} triangles)")));
        }

        if (exceedsTris || exceedsVram)
        {
            string warningText = string.Empty;
            if (exceedsTris && !exceedsVram)
            {
                warningText = $"Player {pair.PlayerName} ({pair.UserData.AliasOrUID}) exceeds your configured triangle warning threshold (" +
                    $"{triUsage}/{config.TrisWarningThresholdThousands * 1000} triangles).";
            }
            else if (!exceedsTris)
            {
                warningText = $"Player {pair.PlayerName} ({pair.UserData.AliasOrUID}) exceeds your configured VRAM warning threshold (" +
                    $"{UiSharedService.ByteToString(vramUsage, true)}/{config.VRAMSizeWarningThresholdMiB} MiB).";
            }
            else
            {
                warningText = $"Player {pair.PlayerName} ({pair.UserData.AliasOrUID}) exceeds both VRAM warning threshold (" +
                    $"{UiSharedService.ByteToString(vramUsage, true)}/{config.VRAMSizeWarningThresholdMiB} MiB) and " +
                    $"triangle warning threshold ({triUsage}/{config.TrisWarningThresholdThousands * 1000} triangles).";
            }

            _mediator.Publish(new NotificationMessage($"{pair.PlayerName} ({pair.UserData.AliasOrUID}) exceeds performance threshold(s)",
                warningText, NotificationType.Warning));
        }

        return null;
    }

    public async Task<string?> CheckTriangleUsageThresholds(Pair pair, CharacterData charaData, bool filterInsteadOfPausing, CancellationToken cancellationToken)
    {
        var config = _playerPerformanceConfigService.Current;

        long triUsage = 0;

        var replacements = GetThresholdReplacements(charaData, includeMinionOrMount: filterInsteadOfPausing);
        if (replacements == null)
        {
            pair.LastAppliedDataTris = 0;

            return null;
        }

        foreach (var hash in GetModelHashes(replacements).ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var triangles = await _xivDataAnalyzer.GetTrianglesByHash(hash).ConfigureAwait(false);
            triUsage += triangles;
        }

        cancellationToken.ThrowIfCancellationRequested();
        pair.LastAppliedDataTris = triUsage;

        _logger.LogDebug("Calculated triangle usage for {p}", pair.PairUIDName);

        // no warning of any kind on ignored pairs
        if (_performanceConfigurationManager.HasOverride(PairOverrideList.AutoThresholdPausing, pair.UserData))
        {
            return null;
        }

        bool isPrefPerm = pair.UserPair.OwnPermissions.HasFlag(API.Data.Enum.UserPermissions.Sticky);

        // now check auto pause
        long triangleLimit = config.TrisAutoPauseThresholdThousands * 1000L;
        if (CheckForThreshold(config.AutoPausePlayersExceedingThresholds, triangleLimit, triUsage, config.AutoPausePlayersWithPreferredPermissionsExceedingThresholds, isPrefPerm))
        {
            var usage = $"{triUsage}/{triangleLimit} triangles";
            var exceededThreshold = $"triangle threshold ({usage})";
            if (filterInsteadOfPausing)
            {
                return exceededThreshold;
            }

            var pauseDuration = config.PauseDurationAutoPauseExceedingThresholds;

            if (config.WarnOnPausedExceedingThresholds)
            {
                _mediator.Publish(new NotificationMessage($"{pair.PlayerName} ({pair.UserData.AliasOrUID}) automatically paused",
                    $"Player {pair.PlayerName} ({pair.UserData.AliasOrUID}) exceeded your configured triangle auto pause threshold ({usage})" +
                    " and has been automatically paused " + GetPauseDurationText(pauseDuration), NotificationType.Warning));
            }

            _mediator.Publish(new EventMessage(new Event(pair.PlayerName, pair.UserData, nameof(PlayerPerformanceService), EventSeverity.Warning,
                $"Exceeds triangle threshold: automatically paused ({usage})")));

            PauseForPerformanceThreshold(pair, PauseReason.ThresholdTriangles, pauseDuration);

            return exceededThreshold;
        }

        return null;
    }

    public async Task<string?> CheckVramUsageThresholds(Pair pair, CharacterData charaData, List<DownloadFileTransfer> toDownloadFiles, bool filterInsteadOfPausing, CancellationToken cancellationToken)
    {
        var config = _playerPerformanceConfigService.Current;
        var compressionRedirects = pair.ActiveCompressionRedirects;

        long vramUsage = 0;

        var replacements = GetThresholdReplacements(charaData, includeMinionOrMount: filterInsteadOfPausing);
        if (replacements == null)
        {
            pair.LastAppliedApproximateVRAMBytes = 0;

            return null;
        }

        var moddedTextureHashes = replacements
            .Where(p => string.IsNullOrWhiteSpace(p.FileSwapPath)&& !string.IsNullOrWhiteSpace(p.Hash) 
            && p.GamePaths.Any(g => g.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)))
            .Select(p => compressionRedirects.GetValueOrDefault(p.Hash, p.Hash))
            .Where(hash => !string.IsNullOrWhiteSpace(hash))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var fileCaches = await _fileCacheManager.GetFirstFileCacheEntitiesByHashes(moddedTextureHashes.Except(toDownloadFiles.Select(file => file.Hash), StringComparer.OrdinalIgnoreCase), cancellationToken).ConfigureAwait(false);
        foreach (var hash in moddedTextureHashes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long fileSize = 0;
            var download = toDownloadFiles.Find(f => string.Equals(hash, f.Hash, StringComparison.OrdinalIgnoreCase));
            if (download != null)
            {
                fileSize = download.TotalRaw;
            }
            else
            {
                if (!fileCaches.TryGetValue(hash.Trim().ToUpperInvariant(), out var fileEntry) || fileEntry == null)
                {
                    continue;
                }
                if (fileEntry.Size < 0)
                {
                    fileEntry.Size = new FileInfo(fileEntry.ResolvedFilepath).Length;
                    await _fileCacheManager.UpdateFileCache(fileEntry, computeProperties: false, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                fileSize = fileEntry.Size;
            }
            vramUsage += fileSize;
        }

        cancellationToken.ThrowIfCancellationRequested();
        pair.LastAppliedApproximateVRAMBytes = vramUsage;

        _logger.LogDebug("Calculated VRAM usage for {p}", pair.PairUIDName);

        pair.LastAppliedCompressedAlternates = compressionRedirects.Count;

        // no warning of any kind on ignored pairs
        if (_performanceConfigurationManager.HasOverride(PairOverrideList.AutoThresholdPausing, pair.UserData))
        {
            return null;
        }

        bool isPrefPerm = pair.UserPair.OwnPermissions.HasFlag(API.Data.Enum.UserPermissions.Sticky);

        // now check auto pause
        int vramLimitMiB = config.VRAMSizeAutoPauseThresholdMiB;
        if (CheckForThreshold(config.AutoPausePlayersExceedingThresholds, vramLimitMiB * 1024L * 1024L, vramUsage, config.AutoPausePlayersWithPreferredPermissionsExceedingThresholds, isPrefPerm))
        {
            var usage = $"{UiSharedService.ByteToString(vramUsage, addSuffix: true)}/{vramLimitMiB} MiB";
            var exceededThreshold = $"VRAM threshold ({usage})";
            if (filterInsteadOfPausing)
            {
                return exceededThreshold;
            }

            var pauseDuration = config.PauseDurationAutoPauseExceedingThresholds;

            if (config.WarnOnPausedExceedingThresholds)
            {
                _mediator.Publish(new NotificationMessage($"{pair.PlayerName} ({pair.UserData.AliasOrUID}) automatically paused",
                    $"Player {pair.PlayerName} ({pair.UserData.AliasOrUID}) exceeded your configured VRAM auto pause threshold ({usage})" +
                    " and has been automatically paused " + GetPauseDurationText(pauseDuration), NotificationType.Warning));
            }

            _mediator.Publish(new EventMessage(new Event(pair.PlayerName, pair.UserData, nameof(PlayerPerformanceService), EventSeverity.Warning,
                $"Exceeds VRAM threshold: automatically paused ({usage})")));

            PauseForPerformanceThreshold(pair, PauseReason.ThresholdVram, pauseDuration);

            return exceededThreshold;
        }

        return null;
    }

    // Height check
    public bool CheckForRspHeight(Pair pair, CharacterData charaData)
    {
        // don't check stuff if it's not needed
        if (!(_playerPerformanceConfigService.Current.AutoPausePlayersExceedingHeightThresholds || _playerPerformanceConfigService.Current.WarnOnAutoHeightExceedingThreshold))
            return true;

        // whitelist check
        if (_performanceConfigurationManager.HasOverride(PairOverrideList.AutoHeightPausing, pair.UserData))
            return true;

        // Check if we are pausing direct pairs or not
        bool noAutoPauseDirectPairs = _playerPerformanceConfigService.Current.NoAutoPauseDirectPairs;
        if ((pair.IndividualPairStatus == API.Data.Enum.IndividualPairStatus.Bidirectional) && noAutoPauseDirectPairs)
            return true;

        var doAutoPausing = _playerPerformanceConfigService.Current.AutoPausePlayersExceedingHeightThresholds;
        var maxHeight = _playerPerformanceConfigService.Current.MaxHeightAbsolute;
        var manualHeight = _playerPerformanceConfigService.Current.MaxHeightManual;
        var multiMax = _playerPerformanceConfigService.Current.MaxHeightMultiplier;
        var shouldWarn = _playerPerformanceConfigService.Current.WarnOnAutoHeightExceedingThreshold;
        var shouldWarnOnPaused = _playerPerformanceConfigService.Current.WarnOnPausedAutoHeightExceedingThreshold;
        var pauseRspExceeded = false;

        // grab player data from glamourer string
        if (!charaData.GlamourerData.TryGetValue(API.Data.Enum.ObjectKind.Player, out var glamourerData) || string.IsNullOrEmpty(glamourerData))
        {
            return true;
        }

        _logger.LogTrace("Glamourer Dictionary: {data}", glamourerData);
        var (race, gender, height) = GlamourerDecoder.GetRaceAndGender(glamourerData);
        _logger.LogTrace("Glamourer data: {race} {gender}", race, gender);

        // grab rsp data from penumbra manip string
        ManipRsp.GetRspHeightValues(_logger, charaData.ManipulationData, race, gender, out bool hasMin, out float minRsp, out bool hasMax, out float maxRsp);
        _logger.LogTrace("Get RSP Data: {race} {gender} {hasin} {minrsp} {hasmax} {maxrsp}", race, gender, hasMin, minRsp, hasMax, maxRsp);
        ManipRsp.GetDefaultRspValues(race, gender, out var defaultRspMin, out var defaultRspMax);

        // check for rsp vals and calc player height in cm
        var minVal = hasMin ? minRsp : defaultRspMin;
        var maxVal = hasMax ? maxRsp : defaultRspMax;
        var actualRsp = ManipRsp.GetRspFromSlider(minVal, maxVal, height);
        var maxVanillaHeight = HeightConversion.GetCharacterHeightCm(race, gender, defaultRspMax);
        var actualHeight = HeightConversion.GetCharacterHeightCm(race, gender, actualRsp);
        var maxThreshold = maxVanillaHeight * (multiMax / 100f);

        if (!manualHeight)
        {
            pauseRspExceeded = actualHeight > maxThreshold;
        }
        else
        {
            pauseRspExceeded = actualHeight > maxHeight;
        }

        if (shouldWarn && pauseRspExceeded && !doAutoPausing)
        {
            var threshold = manualHeight ? maxHeight : maxThreshold;
            _mediator.Publish(new NotificationMessage($"{pair.PlayerName} ({pair.UserData.AliasOrUID}) threshold warning",
            $"Player {pair.PlayerName} ({pair.UserData.AliasOrUID}) exceeded your configured player height threshold. Their height: {actualHeight:F2}, your threshold: {threshold:F2}",
            MareConfiguration.Models.NotificationType.Warning));
        }

        if (pauseRspExceeded && doAutoPausing)
        {
            _logger.LogWarning("Pair {name} exceeds your height min/max threshold and will be paused.", pair.PairUIDName);
            var pauseDuration = _playerPerformanceConfigService.Current.PauseDurationAutoPauseExceedingHeightThresholds;
            var threshold = manualHeight ? maxHeight : maxThreshold;
            pair.PublishEvent(nameof(PlayerPerformanceService), $"Auto paused for exceeding the height threshold ({actualHeight:F2} cm / {threshold:F2} cm).", EventSeverity.Warning, coalesce: true);
            if (shouldWarnOnPaused)
            {
                _mediator.Publish(new NotificationMessage($"{pair.PlayerName} ({pair.UserData.AliasOrUID}) automatically paused",
                $"Player {pair.PlayerName} ({pair.UserData.AliasOrUID}) exceeded your configured player height threshold and has been automatically paused " + GetPauseDurationText(pauseDuration) +
                $"Their height: {actualHeight:F2}, your threshold: {threshold:F2}",
                MareConfiguration.Models.NotificationType.Warning));
            }
            _mediator.Publish(new PauseMessage(pair.UserData, PauseReason.ThresholdHeight, pauseDuration));

            return false;
        }

        return true;
    }

    private static IEnumerable<string> GetModelHashes(IEnumerable<FileReplacementData> replacements) => replacements
        .Where(p => string.IsNullOrWhiteSpace(p.FileSwapPath) && !string.IsNullOrWhiteSpace(p.Hash) && p.GamePaths.Any(g => g.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)))
        .Select(p => p.Hash)
        .Distinct(StringComparer.OrdinalIgnoreCase);

    private void PauseForPerformanceThreshold(Pair pair, PauseReason reason, PauseDuration pauseDuration)
    {
        _mediator.Publish(new PauseMessage(pair.UserData, reason, pauseDuration, OnPaused: () =>
        {
            if (!_playerPerformanceConfigService.Current.AutoPausePlayersExceedingThresholds)
            {
                _mediator.Publish(new UnpauseByReasonMessage(reason));
            }
        }));
    }

    private static IEnumerable<FileReplacementData>? GetThresholdReplacements(CharacterData charaData, bool includeMinionOrMount)
    {
        var playerReplacements = charaData.FileReplacements.GetValueOrDefault(API.Data.Enum.ObjectKind.Player);
        if (includeMinionOrMount && charaData.FileReplacements.TryGetValue(API.Data.Enum.ObjectKind.MinionOrMount, out var mountReplacements))
        {
            return playerReplacements?.Concat(mountReplacements) ?? mountReplacements;
        }

        return playerReplacements;
    }

    private static bool CheckForThreshold(bool thresholdEnabled, long threshold, long value, bool checkForPrefPerm, bool isPrefPerm) =>
        thresholdEnabled && threshold > 0 && threshold < value && ((checkForPrefPerm && isPrefPerm) || !isPrefPerm);

    private static string GetPauseDurationText(PauseDuration pauseDuration)
    {
        return pauseDuration switch
        {
            PauseDuration.ThirtyMinutes => "for 30 minutes. ",
            PauseDuration.FourHours => "for 4 hours. ",
            PauseDuration.EightHours => "for 8 hours. ",
            PauseDuration.Indefinitely => "until you unpause them. ",
            _ => string.Empty
        };
    }
}