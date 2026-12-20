using System;
using System.Net.Http.Headers;

namespace Jellyfin.Plugin.Completionist;

/// <summary>How long to wait before retrying a rate-limited request.</summary>
internal static class RetryAfter
{
    /// <summary>The shortest wait.</summary>
    internal static readonly TimeSpan Min = TimeSpan.FromSeconds(0.5);

    /// <summary>The longest wait, so a bad or hostile header can't stall a check.</summary>
    internal static readonly TimeSpan Max = TimeSpan.FromSeconds(60);

    /// <summary>Keeps a wait within <see cref="Min"/> and <see cref="Max"/>.</summary>
    /// <param name="delay">The wait asked for.</param>
    /// <returns>The wait to use.</returns>
    internal static TimeSpan Clamp(TimeSpan delay) => delay < Min ? Min : delay > Max ? Max : delay;

    /// <summary>The wait a number of seconds (e.g. Discord's retry_after) asks for, kept within range.</summary>
    /// <param name="seconds">The seconds asked for.</param>
    /// <returns>The wait to use.</returns>
    internal static TimeSpan FromSeconds(double seconds)
        => double.IsNaN(seconds) ? Min : TimeSpan.FromSeconds(Math.Clamp(seconds, Min.TotalSeconds, Max.TotalSeconds));

    /// <summary>The wait a Retry-After header asks for, kept within range.</summary>
    /// <param name="header">The response's Retry-After header, if any.</param>
    /// <returns>The clamped delta, or null if the header has none.</returns>
    internal static TimeSpan? FromHeader(RetryConditionHeaderValue? header)
        => header?.Delta is TimeSpan delta ? Clamp(delta) : null;
}
