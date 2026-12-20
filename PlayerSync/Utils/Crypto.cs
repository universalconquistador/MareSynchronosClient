using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace MareSynchronos.Utils;

public static class Crypto
{
    private static readonly ConcurrentDictionary<(string, ushort), string> _hashListPlayersSHA256 = new();
    private static readonly ConcurrentDictionary<string, string> _hashListSHA256 = new(StringComparer.Ordinal);

    public static string GetFileHash(this string filePath)
    {
        // Streaming hash to avoid allocating an entire file buffer
        using var sha1 = SHA1.Create();
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1024 * 1024, options: FileOptions.SequentialScan);
        var hashBytes = sha1.ComputeHash(fs);

        return Convert.ToHexString(hashBytes);
    }

    public static async Task<string> GetStreamHashAsync(Stream stream, CancellationToken token = default)
    {
        return Convert.ToHexString(await SHA1.HashDataAsync(stream, token).ConfigureAwait(false));
    }

    public static string GetHash256(this (string, ushort) playerToHash)
    {
        return _hashListPlayersSHA256.GetOrAdd(playerToHash, static player => ComputeHashSHA256(player.Item1 + player.Item2.ToString()));
    }

    public static string GetHash256(this string stringToHash)
    {
        return _hashListSHA256.GetOrAdd(stringToHash, ComputeHashSHA256);
    }

    private static string ComputeHashSHA256(string value)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
}
