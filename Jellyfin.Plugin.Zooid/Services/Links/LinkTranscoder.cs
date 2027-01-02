using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Zooid.Configuration;
using Jellyfin.Plugin.Zooid.Models.Configuration;
using Jellyfin.Plugin.Zooid.Services.Clients;
using Jellyfin.Plugin.Zooid.Services.Configuration;
using Jellyfin.Plugin.Zooid.Utilities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Net;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Siphonophore.Stolon;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// Answers a player's HLS request for a link from a transcode its source runs, when that source transcodes for this server.
/// The source is picked when the player reads the playlist, and every segment of that play comes from it. A play the source cannot
/// transcode, or stops transcoding, is left to this server's own transcode.
/// </summary>
[PluginService(ServiceLifetime.Singleton)]
public sealed class LinkTranscoder
{
    private const int MaxPlays = 1000;

    private readonly IPluginConfigurationManager _configManager;
    private readonly ISourceServerClientFactory _clientFactory;
    private readonly ILinkAccess _access;
    private readonly LinkGrants _grants;
    private readonly LinkHealth _health;
    private readonly IServiceProvider _services;
    private readonly ILogger<LinkTranscoder> _logger;
    private readonly ExpiringMap<string, LinkRoute> _plays = new(MaxPlays, PlayLife, comparer: StringComparer.Ordinal);

    /// <summary>The plays this server transcodes itself, so each of their segments comes from the same transcode.</summary>
    private readonly ExpiringMap<string, bool> _here = new(MaxPlays, PlayLife, comparer: StringComparer.Ordinal);

    /// <summary>The waits before a source that failed is asked again.</summary>
    private static readonly TimeSpan[] Waits = { TimeSpan.Zero, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(1500) };

    /// <summary>The play sessions that stopped a moment ago.</summary>
    private readonly ExpiringMap<string, bool> _ended = new(MaxPlays, TimeSpan.FromSeconds(10), comparer: StringComparer.Ordinal);

    /// <summary>How soon a player asks for a transcode when direct play fails.</summary>
    private static readonly TimeSpan DirectFailsWithin = TimeSpan.FromSeconds(30);

    /// <summary>When each viewer first asked for a link's file as it is, which is not moved by the requests that follow.</summary>
    private readonly ExpiringMap<string, long> _direct = new(MaxPlays, PlayLife, comparer: StringComparer.Ordinal);

    /// <summary>When each play that has no part yet was asked for.</summary>
    private readonly ExpiringMap<string, long> _waiting = new(MaxPlays, PlayLife, comparer: StringComparer.Ordinal);

    /// <summary>What each play session is transcoded to, for the dashboard.</summary>
    private readonly ExpiringMap<string, TranscodingInfo> _shown = new(MaxPlays, PlayLife, comparer: StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="LinkTranscoder"/> class.
    /// </summary>
    /// <param name="configManager">Reads the plugin configuration.</param>
    /// <param name="clientFactory">Builds clients for other servers.</param>
    /// <param name="access">Tells which sources transcode.</param>
    /// <param name="grants">The plays in progress.</param>
    /// <param name="health">Remembers which servers did not answer.</param>
    /// <param name="services">Resolves the user and media source managers on demand.</param>
    /// <param name="logger">Writes log entries.</param>
    public LinkTranscoder(IPluginConfigurationManager configManager, ISourceServerClientFactory clientFactory, ILinkAccess access, LinkGrants grants, LinkHealth health, IServiceProvider services, ILogger<LinkTranscoder> logger)
    {
        ArgumentNullException.ThrowIfNull(configManager);
        ArgumentNullException.ThrowIfNull(clientFactory);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(grants);
        ArgumentNullException.ThrowIfNull(health);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(logger);
        _configManager = configManager;
        _clientFactory = clientFactory;
        _access = access;
        _grants = grants;
        _health = health;
        _services = services;
        _logger = logger;
    }

    /// <summary>Gets the plays remembered as transcoded by their source.</summary>
    public int Remembered => _plays.Count;

    /// <summary>Gets how long a play is remembered after its last segment, so one paused for hours goes on from the same source.</summary>
    public static TimeSpan PlayLife { get; } = TimeSpan.FromHours(12);

    /// <summary>Gets how long a source has to start sending a segment, which on a seek includes starting its transcode.</summary>
    public static TimeSpan SegmentTimeout { get; } = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Notes that a play session stopped. A segment its player asked for just before would otherwise start a transcode again,
    /// on the source or here, and it would run for a minute with nobody watching.
    /// </summary>
    /// <param name="playSessionId">The play session.</param>
    public void Ended(string? playSessionId)
    {
        if (!string.IsNullOrEmpty(playSessionId))
        {
            _ended.Set(playSessionId, true);
            if (_shown.TryGet(playSessionId, out _))
            {
                _logger.LogInformation("Zooid transcode {Play}: stopped", LinkTranscodes.NameOf(playSessionId));
            }
        }
    }

    /// <summary>Notes that a play session goes on, as when a player reports it again after a stop.</summary>
    /// <param name="playSessionId">The play session.</param>
    public void GoesOn(string? playSessionId)
    {
        if (!string.IsNullOrEmpty(playSessionId))
        {
            _ended.Remove(playSessionId);
        }
    }

    /// <summary>What a source transcodes a play session to, or null when none does.</summary>
    /// <param name="playSessionId">The play session.</param>
    /// <returns>What the dashboard shows of the transcode, or null.</returns>
    public TranscodingInfo? ShownFor(string? playSessionId)
        => !string.IsNullOrEmpty(playSessionId) && _shown.TryGet(playSessionId, out var info) ? info : null;

    /// <summary>Notes that a player asked for a link's file as it is, so a transcode right after it is known to follow a failure.</summary>
    /// <param name="link">The link.</param>
    /// <param name="userId">The user playing it.</param>
    public void PlaysDirectly(LinkEntry link, Guid userId)
    {
        ArgumentNullException.ThrowIfNull(link);
        var key = DirectKey(link, userId);
        if (!_direct.TryGet(key, out _))
        {
            _direct.Set(key, Stopwatch.GetTimestamp());
        }
    }

    /// <summary>Forgets that a player asked for a link's file as it is, since a new play begins.</summary>
    /// <param name="link">The link.</param>
    /// <param name="userId">The user playing it.</param>
    public void Begins(LinkEntry link, Guid userId)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (_direct.TryGet(DirectKey(link, userId), out var at) && Stopwatch.GetElapsedTime(at) >= DirectFailsWithin)
        {
            _direct.Remove(DirectKey(link, userId));
        }
    }

    /// <summary>Whether a source transcodes a link for a user who may not transcode here.</summary>
    /// <param name="link">The link.</param>
    /// <param name="userId">The user playing it.</param>
    /// <returns><c>true</c> when only the source may.</returns>
    public bool OnlyTheSourceMay(LinkEntry link, Guid userId)
    {
        ArgumentNullException.ThrowIfNull(link);
        return !MayTranscode(userId) && _access.AllowsTranscoding(LinkFallback.ReportedTo(link, _grants.RouteFor(link.LinkId, userId)).ServerKey);
    }

    /// <summary>Answers one HLS request for a link.</summary>
    /// <param name="context">The request, which the caller has checked the viewer's permission for.</param>
    /// <param name="versionId">The version of the item that is the link.</param>
    /// <param name="link">The link.</param>
    /// <param name="userId">The user playing it.</param>
    /// <returns>The answer, or null to transcode here.</returns>
    public async Task<IActionResult?> AnswerAsync(ActionExecutingContext context, Guid versionId, LinkEntry link, Guid userId)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(link);
        var action = (context.ActionDescriptor as ControllerActionDescriptor)?.ActionName;
        var playSession = context.HttpContext.Request.Query["PlaySessionId"].ToString();
        if (playSession.Length == 0)
        {
            playSession = context.HttpContext.Request.Query["DeviceId"].ToString();
        }

        if (playSession.Length == 0 || action is not (LinkTranscodes.PlaylistAction or LinkTranscodes.SegmentAction))
        {
            return null;
        }

        var play = $"{playSession}|{versionId.ToString("N", CultureInfo.InvariantCulture)}|{userId.ToString("N", CultureInfo.InvariantCulture)}";
        try
        {
            return action == LinkTranscodes.PlaylistAction
                ? await PlaylistAsync(context.HttpContext, play, playSession, versionId, link, userId).ConfigureAwait(false)
                : await SegmentAsync(context, play, playSession, versionId, link, userId).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            // The player stopped or seeked, which closes the request.
            return new EmptyResult();
        }
    }

    /// <summary>Picks the source for a play and answers with its playlist, or forgets the play and returns null.</summary>
    private async Task<IActionResult?> PlaylistAsync(HttpContext http, string play, string playSession, Guid versionId, LinkEntry link, Guid userId)
    {
        Forget(play, playSession);
        _here.Remove(play);
        GoesOn(playSession);
        var (server, route) = SourceOf(link, userId);
        if (server is null || LinkViewer.IdFor(server, userId) is not { } viewer)
        {
            return Here(play, link, playSession, server?.DisplayName, "is off");
        }

        if (!_access.AllowsTranscoding(route.ServerKey))
        {
            return Here(play, link, playSession, server.DisplayName, "has Transcode for links off, or its Plays as user may not transcode");
        }

        // A holder stands in for a server that is down, and only streams, so this server transcodes what it sends.
        if (_grants.RouteFor(link.LinkId, userId) is { } granted && granted.ServerKey != route.ServerKey && _health.IsDown(route.ServerKey))
        {
            return Here(play, link, playSession, server.DisplayName, "is down");
        }

        if (Shape(http.Request.Query, versionId, LinkTranscodeQuery.StartKey, LinkTranscodeQuery.LengthKey) is not { } values)
        {
            return Here(play, link, playSession, server.DisplayName, "does not have the track picked");
        }

        _logger.LogInformation("Zooid transcode {Play}: asking '{Server}' for {File}", LinkTranscodes.NameOf(playSession), FormatUtilities.SanitizeForLog(server.DisplayName), FileOf(link));
        var asked = Stopwatch.GetTimestamp();
        var shown = Describe(http.Request.Query, versionId, link, userId);
        using var client = _clientFactory.Create(server);
        for (var attempt = 0; ; attempt++)
        {
            string why;
            bool again;
            try
            {
                var (status, playlist, body) = await client.GetTranscodePlaylistAsync(route.ItemId, viewer, playSession, values, http.RequestAborted).ConfigureAwait(false);
                if (LinkTranscodePlaylist.WithQuery(playlist, http.Request.QueryString.Value ?? string.Empty) is { } dressed)
                {
                    _health.Answered(server.Key);
                    _plays.Set(play, route);
                    _shown.Set(playSession, shown);
                    _waiting.Set(playSession, asked);
                    return new ContentResult { Content = dressed, ContentType = MimeTypes.GetMimeType("playlist.m3u8"), StatusCode = StatusCodes.Status200OK };
                }

                again = Troubled(status);
                why = Answered(status, body);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                again = true;
                why = "did not answer";
                _logger.LogDebug(ex, "No transcode playlist from '{Server}'", FormatUtilities.SanitizeForLog(server.DisplayName));
            }

            if (!again)
            {
                return Here(play, link, playSession, server.DisplayName, why);
            }

            if (attempt >= Waits.Length)
            {
                // Jellyfin here can write the playlist with no ffmpeg, and each segment asks the source again.
                _health.Failed(server.Key);
                Trouble(server, playSession, why);
                return null;
            }

            await Task.Delay(Waits[attempt], http.RequestAborted).ConfigureAwait(false);
        }
    }

    /// <summary>Opens a segment on the source that gave the playlist, or forgets the play and returns null.</summary>
    private async Task<IActionResult?> SegmentAsync(ActionExecutingContext context, string play, string playSession, Guid versionId, LinkEntry link, Guid userId)
    {
        if (_here.TryGet(play, out _))
        {
            return null;
        }

        // A segment whose playlist did not come from the source is asked of it all the same.
        if (!_plays.TryGet(play, out var route))
        {
            (_, route) = SourceOf(link, userId);
            if (!_access.AllowsTranscoding(route.ServerKey))
            {
                return null;
            }
        }

        if (HasEnded(playSession))
        {
            return new NotFoundResult();
        }

        var http = context.HttpContext;
        var segment = $"{context.RouteData.Values["segmentId"]}.{context.RouteData.Values["container"]}";
        if (ServerFor(route) is not { } server
            || LinkViewer.IdFor(server, userId) is not { } viewer
            || Shape(http.Request.Query, versionId) is not { } values)
        {
            Forget(play, playSession);
            return null;
        }

        var mayHere = MayTranscode(userId);
        var client = _clientFactory.Create(server);
        HttpResponseMessage? response = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            deadline.CancelAfter(SegmentTimeout);
            response = await OpenSegmentAsync(client, route.ItemId, segment, viewer, playSession, values, deadline.Token).ConfigureAwait(false);
            _health.Answered(server.Key);
            if (response.IsSuccessStatusCode)
            {
                _plays.Set(play, route);
                var state = response.Headers.TryGetValues(LinkTranscodeState.Header, out var told) ? LinkTranscodeState.Parse(told.FirstOrDefault()) : null;
                _shown.Set(playSession, Describe(http.Request.Query, versionId, link, userId, ShownFor(playSession), state));
                if (_waiting.TryGet(playSession, out var since))
                {
                    _waiting.Remove(playSession);
                    _logger.LogInformation("Zooid transcode {Play}: '{Server}' transcodes ({Ms} ms)", LinkTranscodes.NameOf(playSession), FormatUtilities.SanitizeForLog(server.DisplayName), (long)Stopwatch.GetElapsedTime(since).TotalMilliseconds);
                }

                http.Response.RegisterForDispose(response);
                http.Response.RegisterForDispose(client);
                http.Response.RegisterForDispose(_grants.Hold(link.LinkId, userId));
                return new LinkRelayResult(response, MimeTypes.GetMimeType(segment), LinkStreamer.StallTimeout, _logger);
            }

            if (HasEnded(playSession))
            {
                response.Dispose();
                client.Dispose();
                return new NotFoundResult();
            }

            // What cannot be reached cannot be read by an ffmpeg here either, so the player asks again and the play stays on the source.
            var status = (int)response.StatusCode;
            if (Unreached(status) || !mayHere)
            {
                response.Dispose();
                client.Dispose();
                return Later(server, playSession, Answered(status, null), http);
            }

            Here(play, link, playSession, server.DisplayName, Answered(status, null));
        }
        catch (Exception ex) when (!http.RequestAborted.IsCancellationRequested)
        {
            _health.Failed(server.Key);
            response?.Dispose();
            client.Dispose();
            _logger.LogDebug(ex, "No transcode segment from '{Server}'", FormatUtilities.SanitizeForLog(server.DisplayName));
            return Later(server, playSession, "did not answer", http);
        }
        catch
        {
            client.Dispose();
            throw;
        }

        Forget(play, playSession);
        response?.Dispose();
        client.Dispose();
        return null;
    }

    /// <summary>
    /// Asks for a segment, and again after a dropped connection or a failure of the source. Giving up starts a transcode here beside
    /// the source's, which costs both servers far more than another request.
    /// </summary>
    private async Task<HttpResponseMessage> OpenSegmentAsync(SourceServerClient client, string itemId, string segment, string viewer, string playSession, Dictionary<string, string> values, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var response = await client.OpenTranscodeSegmentAsync(itemId, segment, viewer, playSession, values, cancellationToken).ConfigureAwait(false);

                // A segment is missing when its transcode ended as it was asked for, and asking again starts one.
                if (attempt >= Waits.Length || HasEnded(playSession) || (response.StatusCode != HttpStatusCode.NotFound && !Troubled((int)response.StatusCode)))
                {
                    return response;
                }

                response.Dispose();
            }
            catch (HttpRequestException) when (attempt < Waits.Length && !cancellationToken.IsCancellationRequested)
            {
                // The next request says whether the source is gone.
            }

            await Task.Delay(Waits[attempt], cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Whether an answer tells of trouble that may pass, and not of a refusal.</summary>
    private static bool Troubled(int status) => status >= 500 && status != StatusCodes.Status501NotImplemented;

    /// <summary>Whether an answer came from a proxy in front of a source that did not answer.</summary>
    private static bool Unreached(int status)
        => status is StatusCodes.Status502BadGateway or StatusCodes.Status503ServiceUnavailable or StatusCodes.Status504GatewayTimeout;

    /// <summary>The server that transcodes a link for a user, and the item there. A holder has no library to transcode from, so the link's own server is named in its place.</summary>
    private (SourceServer? Server, LinkRoute Route) SourceOf(LinkEntry link, Guid userId)
    {
        var route = LinkFallback.ReportedTo(link, _grants.RouteFor(link.LinkId, userId));
        return (ServerFor(route), route);
    }

    /// <summary>Tells the player to ask for a segment again, and leaves the play with its source.</summary>
    private StatusCodeResult Later(SourceServer server, string playSession, string why, HttpContext http)
    {
        Trouble(server, playSession, why);
        http.Response.Headers.RetryAfter = "1";
        return new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
    }

    private void Trouble(SourceServer server, string playSession, string why)
        => _logger.LogWarning("Zooid transcode {Play}: '{Server}' {Reason}, asking again", LinkTranscodes.NameOf(playSession), FormatUtilities.SanitizeForLog(server.DisplayName), why);

    /// <summary>Leaves a play to this server's own transcode, and says why in the log.</summary>
    private IActionResult? Here(string play, LinkEntry link, string playSession, string? serverName, string why)
    {
        _here.Set(play, true);
        _logger.LogWarning("Zooid transcode {Play}: this server transcodes {File}, since '{Server}' {Reason}", LinkTranscodes.NameOf(playSession), FileOf(link), FormatUtilities.SanitizeForLog(serverName), why);
        return null;
    }

    private static string Answered(int status, string? body)
        => FormatUtilities.SanitizeForLog(string.IsNullOrEmpty(body) ? $"answered {status}" : $"answered {status} ({ReasonText.English(ReasonText.FromBody(body, 100))})", 140);

    private static string FileOf(LinkEntry link) => FormatUtilities.SanitizeForLog(Path.GetFileNameWithoutExtension(link.LinkPath), 120);

    /// <summary>
    /// What shapes the transcode, with each track named by its place inside the file, or null when it needs a track only this server has.
    /// </summary>
    private Dictionary<string, string>? Shape(IQueryCollection query, Guid versionId, params string[] without)
    {
        if (LinkTranscodeQuery.Pick(query, without) is not { } picked)
        {
            return null;
        }

        var values = new Dictionary<string, string>(picked, StringComparer.OrdinalIgnoreCase);
        var streams = _services.GetService<IMediaSourceManager>()?.GetMediaStreams(versionId) ?? Array.Empty<MediaStream>();
        foreach (var name in LinkTranscodeQuery.Tracks.Where(values.ContainsKey))
        {
            if (!int.TryParse(values[name], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var index))
            {
                return null;
            }

            if (index < 0)
            {
                continue;
            }

            if (LinkTracks.PlaceOf(streams, index) is { } place)
            {
                values[name] = place.ToString(CultureInfo.InvariantCulture);
                continue;
            }

            if (name != "SubtitleStreamIndex")
            {
                return null;
            }

            // A subtitle file beside the link is sent from here on its own. One drawn into the picture is named to the source, which holds it too.
            if (Is("SubtitleMethod", "Encode") || Is("AlwaysBurnInSubtitleWhenTranscoding", "true"))
            {
                if (LinkTracks.NameBeside(streams, index) is not { } beside)
                {
                    return null;
                }

                values[name] = beside;
                continue;
            }

            values.Remove("SubtitleStreamIndex");
            values.Remove("SubtitleMethod");
            values.Remove("SubtitleCodec");
        }

        return values;

        bool Is(string name, string value) => string.Equals(query[name].ToString(), value, StringComparison.OrdinalIgnoreCase);
    }

    private bool HasEnded(string playSession) => _ended.TryGet(playSession, out _);

    /// <summary>Forgets a play, which this server transcodes from now on.</summary>
    private void Forget(string play, string playSession)
    {
        _plays.Remove(play);
        _shown.Remove(playSession);
    }

    /// <summary>What a player asked for, and with a segment what the source's ffmpeg makes of it, as the dashboard shows it.</summary>
    private TranscodingInfo Describe(IQueryCollection query, Guid versionId, LinkEntry link, Guid userId, TranscodingInfo? before = null, LinkTranscodeState? state = null)
    {
        var streams = _services.GetService<IMediaSourceManager>()?.GetMediaStreams(versionId) ?? Array.Empty<MediaStream>();
        var video = streams.FirstOrDefault(stream => stream.Type == MediaStreamType.Video);
        var picked = int.TryParse(query["AudioStreamIndex"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var index) ? index : -1;
        var audio = streams.FirstOrDefault(stream => stream.Type == MediaStreamType.Audio && stream.Index == picked) ?? streams.FirstOrDefault(stream => stream.Type == MediaStreamType.Audio);
        var shown = before ?? LinkTranscodeState.Asked(query, video, audio, _direct.TryGet(DirectKey(link, userId), out var at) && Stopwatch.GetElapsedTime(at) < DirectFailsWithin);
        return state?.Over(shown, video, audio) ?? shown;
    }

    private static string DirectKey(LinkEntry link, Guid userId) => link.LinkId + "|" + userId.ToString("N");

    /// <summary>Whether a user may transcode on this server, which Jellyfin checks as its own ffmpeg starts.</summary>
    private bool MayTranscode(Guid userId)
        => _services.GetService<IUserManager>()?.GetUserById(userId)?.HasPermission(PermissionKind.EnableVideoPlaybackTranscoding) == true;

    /// <summary>The server entry a route names, while it is configured and on.</summary>
    private SourceServer? ServerFor(LinkRoute route)
        => _configManager.Configuration.FindServer(route.ServerKey) is { IsEnabled: true, IsConfigured: true } server ? server : null;
}
