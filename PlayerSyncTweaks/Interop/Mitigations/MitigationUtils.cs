using Dalamud.Plugin.Services;
using System;
using System.Security.Cryptography;
using System.Threading;

namespace PlayerSyncTweaks.Interop.Mitigations;

internal static class MitigationUtils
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

    public static bool ShouldLog(ref long caughtCount, ref long nextLogTickMs, out long count)
    {
        count = Interlocked.Increment(ref caughtCount);
        var now = Environment.TickCount64;
        var next = Volatile.Read(ref nextLogTickMs);

        return now >= next && Interlocked.CompareExchange(ref nextLogTickMs, now + 5000, next) == next;
    }
}
