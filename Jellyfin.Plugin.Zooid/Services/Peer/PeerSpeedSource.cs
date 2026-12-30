using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Siphonophore.Stolon;
using Jellyfin.Plugin.Zooid.Utilities;

namespace Jellyfin.Plugin.Zooid.Services.Peer;

/// <summary>
/// Sends the bytes of another server's speed test, one test at a time for each connection. They are made once and read from memory, so a
/// test costs this server its network and little else.
/// </summary>
[PluginService(ServiceLifetime.Singleton)]
public sealed class PeerSpeedSource
{
    /// <summary>The most bytes one test may ask for.</summary>
    public const int MaxBytes = 64 * 1024 * 1024;

    private static readonly byte[] Block = RandomNumberGenerator.GetBytes(64 * 1024);

    private readonly ConcurrentDictionary<string, byte> _running = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Writes a test's bytes as the answer.</summary>
    /// <param name="context">The signed request.</param>
    /// <param name="peerKey">The calling connection's key.</param>
    /// <param name="bytes">How many bytes it asked for.</param>
    /// <param name="speed">The connection's link speed, or null for no limit.</param>
    /// <returns><c>true</c> once written, or <c>false</c> when the connection already runs a test.</returns>
    public async Task<bool> WriteAsync(HttpContext context, string peerKey, int bytes, SpeedBucket? speed)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(peerKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bytes, MaxBytes);
        if (!_running.TryAdd(peerKey, 0))
        {
            return false;
        }

        try
        {
            context.Response.ContentType = "application/octet-stream";
            context.Response.ContentLength = bytes;
            using var throttled = speed is null ? null : new ThrottledWriteStream(context.Response.Body, speed);
            var body = throttled ?? context.Response.Body;
            for (var left = bytes; left > 0; left -= Block.Length)
            {
                await body.WriteAsync(Block.AsMemory(0, Math.Min(left, Block.Length)), context.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The caller measured enough and closed the request.
        }
        finally
        {
            _running.TryRemove(peerKey, out _);
        }

        return true;
    }
}
