using Dalamud.Plugin.Services;
using System.Security.Cryptography;

namespace PlayerSync.Interop.Mitigations;

public static class MitigationUtils
{
    public static unsafe bool MatchesCode(ISigScanner scanner, nint address, int length, string expectedHash, int start = 0)
    {
        var offset = address - scanner.Module.BaseAddress - scanner.TextSectionOffset;
        if (offset < 0 || start < 0 || length <= 0 || offset + start + length > scanner.TextSectionSize)
        {
            return false;
        }

        var code = new ReadOnlySpan<byte>((byte*)scanner.TextSectionBase + offset + start, length);

        return string.Equals(Convert.ToHexString(SHA256.HashData(code)), expectedHash, StringComparison.Ordinal);
    }
}
