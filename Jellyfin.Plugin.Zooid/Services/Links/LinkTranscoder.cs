using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
    private readonly LinkCache? _cache;
    private readonly IServiceProvider _services;
    private readonly ILogger<LinkTranscoder> _logger;
    private readonly ExpiringMap<string, LinkRoute> _plays = new(MaxPlays, PlayLife, comparer: StringComparer.Ordinal);

    /// <summary>The play sessions that stopped a moment ago.</summary>
    private readonly ExpiringMap<string, bool> _ended = new(MaxPlays, TimeSpan.FromSeconds(10), comparer: StringComparer.Ordinal);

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
    /// <param name="cache">The link cache, whose files are transcoded here, or null.</param>
    public LinkTranscoder(IPluginConfigurationManager configManager, ISourceServerClientFactory clientFactory, ILinkAccess access, LinkGrants grants, LinkHealth health, IServiceProvider services, ILogger<LinkTranscoder> logger, LinkCache? cache = null)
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
        _cache = cache;
    }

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
        GoesOn(playSession);

        // A holder has no library to transcode from, so the link's own server is asked in its place.
        var route = LinkFallback.ReportedTo(link, _grants.RouteFor(link.LinkId, userId));
        if (_cache?.Holds(link.LinkId) == true
            || !_access.AllowsTranscoding(route.ServerKey)
            || _health.IsDown(route.ServerKey)
            || !MayTranscode(userId)
            || ServerFor(route) is not { } server
            || LinkViewer.IdFor(server, userId) is not { } viewer
            || Shape(http.Request.Query, versionId, LinkTranscodeQuery.StartKey, LinkTranscodeQuery.LengthKey) is not { } values)
        {
            return null;
        }

        try
        {
            using var client = _clientFactory.Create(server);
            var (status, playlist, body) = await client.GetTranscodePlaylistAsync(route.ItemId, viewer, playSession, values, http.RequestAborted).ConfigureAwait(false);
            _health.Answered(server.Key);
            if (LinkTranscodePlaylist.WithQuery(playlist, http.Request.QueryString.Value ?? string.Empty) is not { } dressed)
            {
                LeftHere(server, link, $"{status} {ReasonText.English(ReasonText.FromBody(body))}");
                return null;
            }

            _plays.Set(play, route);
            _shown.Set(playSession, Describe(http.Request.Query));
            _logger.LogInformation("'{Server}' transcodes {Path} for this server", FormatUtilities.SanitizeForLog(server.DisplayName), FormatUtilities.SanitizeForLog(link.LinkPath));
            return new ContentResult { Content = dressed, ContentType = MimeTypes.GetMimeType("playlist.m3u8"), StatusCode = StatusCodes.Status200OK };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _health.Failed(server.Key);
            LeftHere(server, link, ex.Message);
            return null;
        }
    }

    /// <summary>Opens a segment on the source that gave the playlist, or forgets the play and returns null.</summary>
    private async Task<IActionResult?> SegmentAsync(ActionExecutingContext context, string play, string playSession, Guid versionId, LinkEntry link, Guid userId)
    {
        if (!_plays.TryGet(play, out var route))
        {
            return null;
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
                _shown.Set(playSession, ShownFor(playSession) ?? Describe(http.Request.Query));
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

            LeftHere(server, link, ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (!http.RequestAborted.IsCancellationRequested)
        {
            _health.Failed(server.Key);
            LeftHere(server, link, ex.Message);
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
    /// Asks for a segment, and once more after a dropped connection or a failure of the source. Giving up starts a transcode here beside
    /// the source's, which costs both servers far more than a second request.
    /// </summary>
    private async Task<HttpResponseMessage> OpenSegmentAsync(SourceServerClient client, string itemId, string segment, string viewer, string playSession, Dictionary<string, string> values, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.OpenTranscodeSegmentAsync(itemId, segment, viewer, playSession, values, cancellationToken).ConfigureAwait(false);
            // A segment is missing when its transcode ended as it was asked for, and asking again starts one.
            if (HasEnded(playSession) || (int)response.StatusCode is (< 500 and not StatusCodes.Status404NotFound) or StatusCodes.Status501NotImplemented)
            {
                return response;
            }

            response.Dispose();
        }
        catch (HttpRequestException) when (!cancellationToken.IsCancellationRequested)
        {
            // The second request says whether the source is gone.
        }

        return await client.OpenTranscodeSegmentAsync(itemId, segment, viewer, playSession, values, cancellationToken).ConfigureAwait(false);
    }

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

            // A subtitle file beside the link is sent from here on its own, unless it must be drawn into the picture.
            if (name != "SubtitleStreamIndex" || Is("SubtitleMethod", "Encode") || Is("AlwaysBurnInSubtitleWhenTranscoding", "true"))
            {
                return null;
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

    /// <summary>What a player asked for, as the dashboard shows a transcode. The first codec named is the one Jellyfin picks to encode.</summary>
    private static TranscodingInfo Describe(IQueryCollection query)
    {
        int? video = Number("VideoBitrate"), audio = Number("AudioBitrate");
        return new TranscodingInfo
        {
            VideoCodec = First("VideoCodec"),
            AudioCodec = First("AudioCodec"),
            Container = First("SegmentContainer"),
            Bitrate = video is null && audio is null ? null : (video ?? 0) + (audio ?? 0),
            Width = Number("MaxWidth") ?? Number("Width"),
            Height = Number("MaxHeight") ?? Number("Height"),
            AudioChannels = Number("TranscodingMaxAudioChannels"),
            TranscodeReasons = Enum.TryParse<TranscodeReason>(query["TranscodeReasons"].ToString(), true, out var reasons) ? reasons : default
        };

        string? First(string name) => query[name].ToString().Split(',')[0] is { Length: > 0 } value ? value : null;
        int? Number(string name) => int.TryParse(query[name].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    /// <summary>Whether this server's own rules let a user transcode, which Jellyfin would check as its ffmpeg starts.</summary>
    private bool MayTranscode(Guid userId)
        => _services.GetService<IUserManager>()?.GetUserById(userId)?.HasPermission(PermissionKind.EnableVideoPlaybackTranscoding) == true;

    /// <summary>The server entry a route names, while it is configured and on.</summary>
    private SourceServer? ServerFor(LinkRoute route)
        => _configManager.Configuration.FindServer(route.ServerKey) is { IsEnabled: true, IsConfigured: true } server ? server : null;

    /// <summary>Logs that a play is transcoded here after its source could not.</summary>
    private void LeftHere(SourceServer server, LinkEntry link, string why)
        => _logger.LogWarning(
            "'{Server}' could not transcode {Path}, so this server transcodes it: {Reason}",
            FormatUtilities.SanitizeForLog(server.DisplayName),
            FormatUtilities.SanitizeForLog(link.LinkPath),
            FormatUtilities.SanitizeForLog(why, 300));
}
