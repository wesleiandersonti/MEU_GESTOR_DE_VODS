using System;

namespace MeuGestorVODs;

internal static class OfflineRemovalPolicy
{
    // Error is the default for an untested M3UEntry. Never remove on status alone.
    public static bool ShouldRemove(DateTime? lastCheckedAt, bool checkerError) =>
        lastCheckedAt.HasValue && checkerError;
}