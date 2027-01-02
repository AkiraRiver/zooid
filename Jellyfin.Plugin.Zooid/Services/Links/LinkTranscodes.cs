using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Jellyfin.Plugin.Zooid.Models.Configuration;
using Jellyfin.Plugin.Zooid.Models.Peer;
using Jellyfin.Plugin.Zooid.Utilities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Siphonophore.Stolon;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// Transcodes this server's files for a linking server's players. It runs Jellyfin's own HLS actions inside the signed request, as the
/// connection's Plays as user, so this server's encoding settings and hardware apply and no Jellyfin token is made.
/// </summary>
[PluginService(ServiceLifetime.Singleton)]
public sealed class LinkTranscodes
{
    /// <summary>The Jellyfin controller that transcodes to HLS.</summary>
    public const string Controller = "DynamicHls";

    /// <summary>Its action that lists a video's segments.</summary>
    public const string PlaylistAction = "GetVariantHlsVideoPlaylist";

    /// <summary>The most players remembered at once.</summary>
    private const int MaxPlayers = 1000;

    /// <summary>Its action that makes and sends one segment.</summary>
    public const string SegmentAction = "GetHlsVideoSegment";

    private readonly JellyfinActions _actions;
    private readonly IMediaSourceManager _mediaSources;
    private readonly ITranscodeManager _transcodes;
    private readonly ILogger _logger;

    /// <summary>The transcode each player of a linking server watches now.</summary>
    private readonly ExpiringMap<string, string> _playing = new(MaxPlayers, TimeSpan.FromHours(6), comparer: StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="LinkTranscodes"/> class.
    /// </summary>
    /// <param name="actions">Runs Jellyfin's HLS actions.</param>
    /// <param name="mediaSources">Reads the item's tracks.</param>
    /// <param name="transcodes">Keeps and ends the transcodes they start.</param>
    /// <param name="logger">Writes log entries, or null for none.</param>
    public LinkTranscodes(JellyfinActions actions, IMediaSourceManager mediaSources, ITranscodeManager transcodes, ILogger<LinkTranscodes>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(mediaSources);
        ArgumentNullException.ThrowIfNull(transcodes);
        _actions = actions;
        _mediaSources = mediaSources;
        _transcodes = transcodes;
        _logger = logger ?? NullLogger<LinkTranscodes>.Instance;
    }

    /// <summary>What ffmpeg does here for the play a report names.</summary>
    /// <param name="peer">The linking server.</param>
    /// <param name="report">The playback report.</param>
    /// <returns>The state, or null when nothing runs for it.</returns>
    public LinkTranscodeState? StateOf(SourceServer peer, PeerPlaybackReport report)
    {
        ArgumentNullException.ThrowIfNull(peer);
        ArgumentNullException.ThrowIfNull(report);
        return !string.IsNullOrEmpty(report.PlaySessionId) && !string.IsNullOrEmpty(report.ViewerId) && Guid.TryParse(report.ItemId, out var itemId)
            ? LinkTranscodeState.Of(_transcodes.GetTranscodingJob(SessionFor(peer, report.ViewerId, itemId, report.PlaySessionId)))
            : null;
    }

    /// <summary>The short name both servers' logs give one play, so its lines can be found on each.</summary>
    /// <param name="playSessionId">The play session on the linking server.</param>
    /// <returns>The first characters of the ID, or a dash for none.</returns>
    public static string NameOf(string? playSessionId)
        => string.IsNullOrEmpty(playSessionId) ? "-" : FormatUtilities.SanitizeForLog(playSessionId.Length > 8 ? playSessionId[..8] : playSessionId);

    /// <summary>
    /// The play session a transcode runs under here. Jellyfin reuses the file of a play session it knows, so the ID is bound to
    /// the connection, viewer, and item, and one of them can never name another's.
    /// </summary>
    /// <param name="peer">The linking server.</param>
    /// <param name="viewerId">The opaque ID of the viewer.</param>
    /// <param name="itemId">The item transcoded.</param>
    /// <param name="playSessionId">The play session on the linking server.</param>
    /// <returns>The play session here.</returns>
    public static string SessionFor(SourceServer peer, string viewerId, Guid itemId, string playSessionId)
    {
        ArgumentNullException.ThrowIfNull(peer);
        return HashUtilities.Sha256Hex($"{peer.Key}|{viewerId}|{itemId.ToString("N", CultureInfo.InvariantCulture)}|{playSessionId}", 32);
    }

    /// <summary>Reads the playlist of a transcode.</summary>
    /// <param name="context">The signed request that asks for it.</param>
    /// <param name="itemId">The item, which the caller has checked.</param>
    /// <param name="session">The play session from <see cref="SessionFor"/>.</param>
    /// <param name="playsAs">The connection's Plays as user, or null for none.</param>
    /// <returns>The playlist with no query of this server's in it, or null when Jellyfin gives none.</returns>
    public async Task<string?> PlaylistAsync(HttpContext context, Guid itemId, string session, Guid? playsAs)
    {
        ArgumentNullException.ThrowIfNull(context);
        var response = context.Response;
        var original = response.Body;
        using var held = new MemoryStream();
        try
        {
            response.Body = held;
            if (!await RunAsync(context, PlaylistAction, itemId, "main.m3u8", new RouteValueDictionary(), session, playsAs).ConfigureAwait(false)
                || response.StatusCode != StatusCodes.Status200OK)
            {
                _logger.LogWarning("Zooid transcode {Play}: no playlist ({Status})", NameOf(context.Request.Query["session"]), response.StatusCode);
                return null;
            }
        }
        finally
        {
            // The route answers in its own words, so nothing Jellyfin set on the answer is kept.
            response.Body = original;
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentLength = null;
            response.ContentType = null;
        }

        return LinkTranscodePlaylist.WithQuery(Encoding.UTF8.GetString(held.ToArray()), string.Empty);
    }

    /// <summary>Makes one segment of a transcode and writes it as the answer.</summary>
    /// <param name="context">The signed request that asks for it.</param>
    /// <param name="itemId">The item, which the caller has checked.</param>
    /// <param name="segmentId">The segment, or -1 for the header an MP4 playlist starts with.</param>
    /// <param name="container">The segment's container, ts or mp4.</param>
    /// <param name="session">The play session from <see cref="SessionFor"/>.</param>
    /// <param name="playsAs">The connection's Plays as user, or null for none.</param>
    /// <param name="speed">The speed to send at, or null for no limit.</param>
    /// <returns><c>true</c> once the answer is written, or <c>false</c> when this server cannot transcode the request.</returns>
    public async Task<bool> SegmentAsync(HttpContext context, Guid itemId, int segmentId, string container, string session, Guid? playsAs, SpeedBucket? speed)
    {
        ArgumentNullException.ThrowIfNull(context);
        var number = segmentId.ToString(CultureInfo.InvariantCulture);
        var name = NameOf(context.Request.Query["session"]);
        var values = new RouteValueDictionary { ["playlistId"] = "main", ["segmentId"] = number, ["container"] = container };
        var original = context.Response.Body;
        using var throttled = speed is null ? null : new ThrottledWriteStream(original, speed);
        try
        {
            if (throttled is not null)
            {
                context.Response.Body = throttled;
            }

            context.Response.OnStarting(() =>
            {
                if (LinkTranscodeState.Of(_transcodes.GetTranscodingJob(session)) is { } state)
                {
                    context.Response.Headers[LinkTranscodeState.Header] = state.Write();
                }

                return Task.CompletedTask;
            });
            var running = _transcodes.GetTranscodingJob(session) is not null;
            var asked = Stopwatch.GetTimestamp();
            var written = await RunAsync(context, SegmentAction, itemId, $"hls1/main/{number}.{container}", values, session, playsAs).ConfigureAwait(false);
            var took = (long)Stopwatch.GetElapsedTime(asked).TotalMilliseconds;
            if (written && context.Response.StatusCode < StatusCodes.Status400BadRequest)
            {
                if (!running)
                {
                    _logger.LogInformation("Zooid transcode {Play}: started ({Ms} ms)", name, took);
                }
            }
            else if (!context.RequestAborted.IsCancellationRequested)
            {
                _logger.LogWarning("Zooid transcode {Play}: part {Segment} failed ({Status}), see the newest FFmpeg log", name, segmentId, context.Response.StatusCode);
            }

            return written;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !context.RequestAborted.IsCancellationRequested)
        {
            _logger.LogWarning("Zooid transcode {Play}: part {Segment} failed ({Reason}), see the newest FFmpeg log", name, segmentId, FormatUtilities.SanitizeForLog(ex.Message, 100));
            throw;
        }
        finally
        {
            context.Response.Body = original;
        }
    }

    /// <summary>
    /// Follows the linking server's playback reports. A stop ends the transcode, and any other report keeps it for a paused player.
    /// </summary>
    /// <param name="peer">The linking server.</param>
    /// <param name="report">The report, which the caller has checked.</param>
    /// <returns>A task that ends when the report is applied.</returns>
    public async Task ReportAsync(SourceServer peer, PeerPlaybackReport report)
    {
        ArgumentNullException.ThrowIfNull(peer);
        ArgumentNullException.ThrowIfNull(report);
        if (string.IsNullOrEmpty(report.PlaySessionId) || string.IsNullOrEmpty(report.ViewerId) || !Guid.TryParse(report.ItemId, out var itemId))
        {
            return;
        }

        var session = SessionFor(peer, report.ViewerId, itemId, report.PlaySessionId);
        await EndReplacedAsync(peer, report, session).ConfigureAwait(false);
        if (_transcodes.GetTranscodingJob(session) is null)
        {
            return;
        }

        if (report.Event == LinkPlaybackEvent.Stop)
        {
            await _transcodes.KillTranscodingJobs(DeviceFor(session), session, _ => true).ConfigureAwait(false);
            _logger.LogInformation("Zooid transcode {Play}: stopped", NameOf(report.PlaySessionId));
            return;
        }

        _transcodes.PingTranscodingJob(session, report.IsPaused);
    }

    /// <summary>Ends the transcode a player left for another, as when its viewer picks a new quality, which would run on beside the new one.</summary>
    private async Task EndReplacedAsync(SourceServer peer, PeerPlaybackReport report, string session)
    {
        if (string.IsNullOrEmpty(report.SessionKey))
        {
            return;
        }

        var player = peer.Key + "|" + report.SessionKey;
        var left = _playing.TryGet(player, out var last) && !string.Equals(last, session, StringComparison.Ordinal) ? last : null;

        // Players send the stop of what they left after they started the next, and some send it twice, so a stop ends no other transcode.
        if (report.Event == LinkPlaybackEvent.Stop)
        {
            if (left is null)
            {
                _playing.Remove(player);
            }

            return;
        }

        _playing.Set(player, session);
        if (left is not null && _transcodes.GetTranscodingJob(session) is not null && _transcodes.GetTranscodingJob(left) is not null)
        {
            await _transcodes.KillTranscodingJobs(DeviceFor(left), left, _ => true).ConfigureAwait(false);
            _logger.LogInformation("Zooid transcode {Play}: replaced the player's last one", NameOf(report.PlaySessionId));
        }
    }

    /// <summary>The device a transcode runs for, which is no device of this server's own.</summary>
    private static string DeviceFor(string session) => "zooid-transcode-" + session;

    /// <summary>Runs one of Jellyfin's HLS actions as the answer to a request, or returns <c>false</c> when this server cannot.</summary>
    private async Task<bool> RunAsync(HttpContext context, string action, Guid itemId, string file, RouteValueDictionary values, string session, Guid? playsAs)
    {
        if (LinkTranscodeQuery.Pick(context.Request.Query) is not { } picked)
        {
            return false;
        }

        var item = itemId.ToString("N", CultureInfo.InvariantCulture);
        values["itemId"] = item;
        var query = new Dictionary<string, string>(picked, StringComparer.OrdinalIgnoreCase)
        {
            ["MediaSourceId"] = item,
            ["DeviceId"] = DeviceFor(session),
            ["PlaySessionId"] = session
        };

        // The linking server names each track by its place inside the file.
        foreach (var name in LinkTranscodeQuery.Tracks.Where(query.ContainsKey))
        {
            if (name == "SubtitleStreamIndex" && LinkTracks.FindBeside(_mediaSources.GetMediaStreams(itemId), query[name]) is { } beside)
            {
                query[name] = beside.ToString(CultureInfo.InvariantCulture);
                continue;
            }

            if (!int.TryParse(query[name], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var place))
            {
                return false;
            }

            if (place >= 0)
            {
                if (LinkTracks.IndexAt(_mediaSources.GetMediaStreams(itemId), place) is not { } index)
                {
                    return false;
                }

                query[name] = index.ToString(CultureInfo.InvariantCulture);
            }
        }

        return await _actions.RunAsync(context, Controller, action, values, $"/Videos/{item}/{file}", LinkTranscodeQuery.Write(query), playsAs).ConfigureAwait(false);
    }
}
