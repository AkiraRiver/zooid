using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using Jellyfin.Plugin.Zooid.Models.Configuration;
using Jellyfin.Plugin.Zooid.Models.Peer;
using Jellyfin.Plugin.Zooid.Utilities;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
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

    /// <summary>Its action that makes and sends one segment.</summary>
    public const string SegmentAction = "GetHlsVideoSegment";

    private const string UserIdClaim = "Jellyfin-UserId";

    private readonly IActionDescriptorCollectionProvider _actions;
    private readonly IActionInvokerFactory _invokers;
    private readonly ITranscodeManager _transcodes;

    /// <summary>
    /// Initializes a new instance of the <see cref="LinkTranscodes"/> class.
    /// </summary>
    /// <param name="actions">Finds Jellyfin's HLS actions.</param>
    /// <param name="invokers">Runs them.</param>
    /// <param name="transcodes">Keeps and ends the transcodes they start.</param>
    public LinkTranscodes(IActionDescriptorCollectionProvider actions, IActionInvokerFactory invokers, ITranscodeManager transcodes)
    {
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(invokers);
        ArgumentNullException.ThrowIfNull(transcodes);
        _actions = actions;
        _invokers = invokers;
        _transcodes = transcodes;
    }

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
        var values = new RouteValueDictionary { ["playlistId"] = "main", ["segmentId"] = number, ["container"] = container };
        var original = context.Response.Body;
        using var throttled = speed is null ? null : new ThrottledWriteStream(original, speed);
        try
        {
            if (throttled is not null)
            {
                context.Response.Body = throttled;
            }

            return await RunAsync(context, SegmentAction, itemId, $"hls1/main/{number}.{container}", values, session, playsAs).ConfigureAwait(false);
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
        if (_transcodes.GetTranscodingJob(session) is null)
        {
            return;
        }

        if (report.Event == LinkPlaybackEvent.Stop)
        {
            await _transcodes.KillTranscodingJobs(DeviceFor(session), session, _ => true).ConfigureAwait(false);
            return;
        }

        _transcodes.PingTranscodingJob(session, report.IsPaused);
    }

    /// <summary>The device a transcode runs for, which is no device of this server's own.</summary>
    private static string DeviceFor(string session) => "zooid-transcode-" + session;

    /// <summary>Runs one of Jellyfin's HLS actions as the answer to a request, and puts the request back as it was.</summary>
    private async Task<bool> RunAsync(HttpContext context, string action, Guid itemId, string file, RouteValueDictionary values, string session, Guid? playsAs)
    {
        var descriptor = _actions.ActionDescriptors.Items
            .OfType<ControllerActionDescriptor>()
            .FirstOrDefault(a => string.Equals(a.ControllerName, Controller, StringComparison.Ordinal) && string.Equals(a.ActionName, action, StringComparison.Ordinal));
        if (descriptor is null || LinkTranscodeQuery.Pick(context.Request.Query) is not { } picked)
        {
            return false;
        }

        var item = itemId.ToString("N", CultureInfo.InvariantCulture);
        values["controller"] = Controller;
        values["action"] = action;
        values["itemId"] = item;
        var query = new Dictionary<string, string>(picked, StringComparer.OrdinalIgnoreCase)
        {
            ["MediaSourceId"] = item,
            ["DeviceId"] = DeviceFor(session),
            ["PlaySessionId"] = session
        };

        var request = context.Request;
        var (path, queryString, user) = (request.Path, request.QueryString, context.User);
        try
        {
            request.Path = $"/Videos/{item}/{file}";
            request.QueryString = new QueryString(LinkTranscodeQuery.Write(query));
            context.User = new ClaimsPrincipal(playsAs is { } userId
                ? new ClaimsIdentity(new[] { new Claim(UserIdClaim, userId.ToString("N", CultureInfo.InvariantCulture)) }, LinkPolicy.ClientName)
                : new ClaimsIdentity());
            if (_invokers.CreateInvoker(new ActionContext(context, new RouteData(values), descriptor)) is not { } invoker)
            {
                return false;
            }

            await invoker.InvokeAsync().ConfigureAwait(false);
            return true;
        }
        finally
        {
            (request.Path, request.QueryString, context.User) = (path, queryString, user);
        }
    }
}
