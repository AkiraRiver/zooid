using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Zooid.Models.Configuration;
using Jellyfin.Plugin.Zooid.Models.Peer;
using Jellyfin.Plugin.Zooid.Services.Clients;
using Jellyfin.Plugin.Zooid.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Siphonophore.Stolon;

namespace Jellyfin.Plugin.Zooid.Services.Peer;

/// <summary>
/// Measures the latency and speed of one connection when an administrator asks. It never runs by itself. The speed is what a link gets,
/// since the other server holds the test to the connection's link speed.
/// </summary>
[PluginService(ServiceLifetime.Singleton)]
public sealed class PeerSpeedTest
{
    /// <summary>How many calls time the latency, after one that opens the connection.</summary>
    public const int Calls = 8;

    /// <summary>The bytes that arrive before the speed is timed, while the network finds its pace.</summary>
    private const int WarmUp = 1024 * 1024;

    private readonly ISourceServerClientFactory _clientFactory;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, byte> _running = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new instance of the <see cref="PeerSpeedTest"/> class.
    /// </summary>
    /// <param name="clientFactory">Builds the client for the other server.</param>
    /// <param name="time">The clock.</param>
    public PeerSpeedTest(ISourceServerClientFactory clientFactory, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(clientFactory);
        ArgumentNullException.ThrowIfNull(time);
        _clientFactory = clientFactory;
        _time = time;
    }

    /// <summary>Gets how long bytes are read for, which ends the test early on a slow connection.</summary>
    public static TimeSpan ReadFor { get; } = TimeSpan.FromSeconds(6);

    /// <summary>Gets the longest a whole test takes.</summary>
    public static TimeSpan Limit { get; } = TimeSpan.FromSeconds(30);

    /// <summary>Runs one test.</summary>
    /// <param name="server">The connection's entry.</param>
    /// <param name="cancellationToken">Cancels the test.</param>
    /// <returns>What it measured, or why it could not, with the message as kept text.</returns>
    public async Task<PeerSpeedResult> RunAsync(SourceServer server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (!_running.TryAdd(server.Key, 0))
        {
            return new PeerSpeedResult(429, ReasonText.Of(TranslationKeys.SpeedAlreadyRunning));
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Limit);
        try
        {
            using var client = _clientFactory.Create(server);
            var times = new List<double>();
            for (var call = 0; call <= Calls; call++)
            {
                var started = _time.GetTimestamp();
                using var answer = await client.OpenSpeedTestAsync(1, deadline.Token).ConfigureAwait(false);
                if (Refused(answer, server) is { } refused)
                {
                    return refused;
                }

                times.Add(_time.GetElapsedTime(started).TotalMilliseconds);
            }

            // The first call also opens the connection, which a play that follows another does not wait for.
            times.RemoveAt(0);
            var jitter = times.Zip(times.Skip(1), (a, b) => Math.Abs(b - a)).Average();
            var latency = times.Order().ElementAt(times.Count / 2);

            using var response = await client.OpenSpeedTestAsync(PeerSpeedSource.MaxBytes, deadline.Token).ConfigureAwait(false);
            if (Refused(response, server) is { } stopped)
            {
                return stopped;
            }

            var mbps = await ReadAsync(response, deadline.Token).ConfigureAwait(false);
            var fits = mbps >= 100 ? TranslationKeys.SpeedFitsAll : mbps >= 25 ? TranslationKeys.SpeedFitsHd : TranslationKeys.SpeedFitsLittle;
            return new PeerSpeedResult(200, ReasonText.Of(fits), Math.Round(latency, 1), Math.Round(jitter, 1), Math.Round(mbps, 1));
        }
        catch (Exception ex) when (ex is ArgumentException || ex.IsUnreachable(cancellationToken) || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return new PeerSpeedResult(502, ReasonText.Of(TranslationKeys.LinkUnreachable, server.DisplayName));
        }
        finally
        {
            _running.TryRemove(server.Key, out _);
        }
    }

    /// <summary>Why the other server gives no bytes, or null when it does.</summary>
    private static PeerSpeedResult? Refused(HttpResponseMessage answer, SourceServer server)
        => answer.StatusCode switch
        {
            HttpStatusCode.OK => null,
            HttpStatusCode.NotFound => new PeerSpeedResult(404, ReasonText.Of(TranslationKeys.SpeedNeedsNewer, server.DisplayName)),
            HttpStatusCode.TooManyRequests => new PeerSpeedResult(429, ReasonText.Of(TranslationKeys.SpeedAlreadyRunning)),
            _ => new PeerSpeedResult((int)answer.StatusCode, ReasonText.Of(TranslationKeys.LinkSourceAnswered, (int)answer.StatusCode, string.Empty))
        };

    /// <summary>Reads the test's bytes for a while and works out their speed, in megabits per second.</summary>
    private async Task<double> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var buffer = new byte[128 * 1024];
        var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (body.ConfigureAwait(false))
        {
            var started = _time.GetTimestamp();
            var (timedFrom, timed, total) = (started, 0L, 0L);
            int read;
            while ((read = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total == read || (total >= WarmUp && total - read < WarmUp))
                {
                    // Timed from the first bytes, and again once warm, so the wait for them is not counted.
                    (timedFrom, timed) = (_time.GetTimestamp(), 0);
                }
                else
                {
                    timed += read;
                }

                if (_time.GetElapsedTime(started) >= ReadFor)
                {
                    break;
                }
            }

            var seconds = _time.GetElapsedTime(timedFrom).TotalSeconds;
            return seconds > 0 ? timed * 8 / 1_000_000.0 / seconds : 0;
        }
    }
}
