using MareSynchronos.API.Data;
using MareSynchronos.FileCache;
using MareSynchronos.WebAPI.Files;
using MareSynchronos.MareConfiguration.Configurations;
using MareSynchronos.Services.VramTools;
using PlayerSync.Utils;

namespace MareSynchronos.Services;

public partial class PlayerPerformanceService
{
    public static long GetAvailableBytes(VramSystemData memory, PlayerPerformanceConfig config)
    {
        var (dedicatedPercent, sharedPercent, ramPercent) = config.GetAdaptiveMemoryPercentages();
        long dedicated = memory.DedicatedTotalBytes * dedicatedPercent / 100 - memory.DedicatedUsedBytes;
        if (dedicatedPercent != 100 || memory.DedicatedUsedBytes <= memory.DedicatedTotalBytes * 90 / 100)
        {
            return dedicated;
        }

        long sharedLimit = memory.SharedTotalBytes * sharedPercent / 100;
        long shared = sharedLimit - memory.SharedUsedBytes;
        long ram = memory.AvailablePhysicalBytes - memory.TotalPhysicalBytes * ramPercent / 100;
        bool overLimit = dedicated < 0 || (sharedLimit > 0 && shared < 0) || ram < 0;
        long spillover = sharedLimit > 0 ? Math.Max(0, Math.Min(shared, ram)) : 0;

        return overLimit ? -1 : dedicated + spillover;
    }

    public long GetCachedTriangles(CharacterData data)
    {
        long total = 0;
        foreach (var hash in GetModelHashes(data.FileReplacements.Values.SelectMany(files => files)))
        {
            if (!_xivDataAnalyzer.TryGetCachedTriangles(hash, out var count))
            {
                return -1;
            }

            total += count;
        }

        return total;
    }

    public async Task<(long Bytes, long Additional)> GetAppearanceSizeAsync(CharacterData source, CharacterData? applied, IReadOnlyDictionary<string, string> redirects,
        Dictionary<string, FileCacheEntity?>? files, CancellationToken token, FileDownloadManager? downloads = null)
    {
        var hashes = GetAppearanceHashes(source, redirects);
        if (hashes.Count == 0)
        {
            return (0, 0);
        }

        var existing = applied == null ? null : applied.FileReplacements == source.FileReplacements ? hashes : GetAppearanceHashes(applied, redirects);
        Dictionary<string, long>? pending = null;
        if (downloads != null)
        {
            if (downloads.ForbiddenTransfers.Count > 0)
            {
                hashes.ExceptWith(downloads.ForbiddenTransfers.Select(file => file.Hash));
            }

            pending = new(downloads.CurrentDownloads.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var file in downloads.CurrentDownloads)
            {
                pending[file.Hash] = file.TotalRaw;
            }
        }

        if (files == null || downloads != null && hashes.Any(hash => files.GetValueOrDefault(hash) == null && pending?.ContainsKey(hash) != true))
        {
            files = await _fileCacheManager.GetFirstFileCacheEntitiesByHashes(hashes.Where(hash => pending?.ContainsKey(hash) != true), token, validate: false).ConfigureAwait(false);
        }

        long total = 0;
        long additional = 0;
        foreach (var hash in hashes)
        {
            long size;
            if (files.TryGetValue(hash, out var file) && file != null)
            {
                size = file.Size >= 0 ? file.Size : new FileInfo(file.ResolvedFilepath).Length;
            }
            else if (pending == null || !pending.TryGetValue(hash, out size) || size <= 0)
            {
                return (-1, -1);
            }

            total += size;
            if (existing?.Contains(hash) != true)
            {
                additional += size;
            }
        }

        return (total, additional);
    }

    private static HashSet<string> GetAppearanceHashes(CharacterData data, IReadOnlyDictionary<string, string> redirects)
    {
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var files in data.FileReplacements.Values)
        {
            foreach (var file in files)
            {
                if (!string.IsNullOrWhiteSpace(file.FileSwapPath) || string.IsNullOrWhiteSpace(file.Hash))
                {
                    continue;
                }

                if (Array.Exists(file.GamePaths, path => path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) 
                    || path.EndsWith(".atex", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)))
                {
                    hashes.Add(StringUtils.NormalizeHash(redirects.GetValueOrDefault(file.Hash, file.Hash)));
                }
            }
        }

        return hashes;
    }
}