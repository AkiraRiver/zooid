using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Jellyfin.Plugin.Zooid.Configuration;
using Jellyfin.Plugin.Zooid.Services.Clients;
using Jellyfin.Plugin.Zooid.Services.Configuration;
using Jellyfin.Plugin.Zooid.Utilities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Siphonophore.Stolon;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// Answers a player's request for a subtitle or font inside a link's file from its source, which takes it out of the file on its own disk.
/// Jellyfin here would read the whole film across the network for it, and still does when the source cannot answer.
/// </summary>
[PluginService(ServiceLifetime.Singleton)]
public sealed class LinkTrackReader
{
    private readonly IPluginConfigurationManager _configManager;
    private readonly ISourceServerClientFactory _clientFactory;
    private readonly ILinkAccess _access;
    private readonly LinkGrants _grants;
    private readonly LinkHealth _health;
    private readonly LinkCache? _cache;
    private readonly IServiceProvider _services;
    private readonly ILogger<LinkTrackReader> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LinkTrackReader"/> class.
    /// </summary>
    /// <param name="configManager">Reads the plugin configuration.</param>
    /// <param name="clientFactory">Builds clients for other servers.</param>
    /// <param name="access">Tells which sources send tracks on their own.</param>
    /// <param name="grants">The plays in progress.</param>
    /// <param name="health">Remembers which servers did not answer.</param>
    /// <param name="services">Resolves the media source manager on demand.</param>
    /// <param name="logger">Writes log entries.</param>
    /// <param name="cache">The link cache, whose files are read here, or null.</param>
    public LinkTrackReader(IPluginConfigurationManager configManager, ISourceServerClientFactory clientFactory, ILinkAccess access, LinkGrants grants, LinkHealth health, IServiceProvider services, ILogger<LinkTrackReader> logger, LinkCache? cache = null)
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

    /// <summary>Answers one request for a track.</summary>
    /// <param name="context">The request, which the caller has checked the viewer's permission for.</param>
    /// <param name="versionId">The version of the item that is the link.</param>
    /// <param name="link">The link.</param>
    /// <param name="userId">The user playing it.</param>
    /// <returns>The answer, or null to leave the track to Jellyfin here.</returns>
    public async Task<IActionResult?> AnswerAsync(ActionExecutingContext context, Guid versionId, LinkEntry link, Guid userId)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(link);
        var http = context.HttpContext;

        // A holder has no library to read tracks from, so the link's own server is asked in its place.
        var route = LinkFallback.ReportedTo(link, _grants.RouteFor(link.LinkId, userId));
        if (_cache?.Holds(link.LinkId) == true
            || !_access.SendsTracks(route.ServerKey)
            || _health.IsDown(route.ServerKey)
            || _configManager.Configuration.FindServer(route.ServerKey) is not { IsEnabled: true, IsConfigured: true } server
            || LinkViewer.IdFor(server, userId) is not { } viewer
            || PathOf(context, versionId) is not { } track)
        {
            return null;
        }

        var client = _clientFactory.Create(server);
        HttpResponseMessage? response = null;
        try
        {
            response = await client.OpenTrackAsync(route.ItemId, track.Path, viewer, track.Values, http.Request.Headers.Range.ToString(), http.RequestAborted).ConfigureAwait(false);
            _health.Answered(server.Key);
            if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                http.Response.RegisterForDispose(response);
                http.Response.RegisterForDispose(client);
                return new LinkRelayResult(response, track.ContentType, LinkStreamer.StallTimeout, _logger);
            }

            LeftHere(server.DisplayName, link, ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            client.Dispose();
            return new EmptyResult();
        }
        catch (OperationCanceledException)
        {
            // The source is up and still reading the film from its disk, so a read across the network here would only take longer.
            client.Dispose();
            _logger.LogWarning("Zooid track: '{Server}' is still reading {Path}", FormatUtilities.SanitizeForLog(server.DisplayName), FormatUtilities.SanitizeForLog(link.LinkPath));
            return new StatusCodeResult(StatusCodes.Status504GatewayTimeout);
        }
        catch (Exception ex)
        {
            _health.Failed(server.Key);
            LeftHere(server.DisplayName, link, ex.Message);
        }

        response?.Dispose();
        client.Dispose();
        return null;
    }

    /// <summary>What to ask the source for, or null when the request is not for a track inside the file.</summary>
    private (string Path, IEnumerable<KeyValuePair<string, string>> Values, string ContentType)? PathOf(ActionExecutingContext context, Guid versionId)
    {
        var arguments = context.ActionArguments;
        switch ((context.ActionDescriptor as ControllerActionDescriptor)?.ActionName)
        {
            case "GetAttachment" when Argument<int>("index") is { } attachment:
                return ($"Attachments/{attachment.ToString(CultureInfo.InvariantCulture)}", Array.Empty<KeyValuePair<string, string>>(), "application/octet-stream");

            // A query value replaces the route's, as Jellyfin reads them.
            case "GetSubtitle" or "GetSubtitleWithTicks" when (Argument<int>("index") ?? Argument<int>("routeIndex")) is { } index:
                var streams = _services.GetService<IMediaSourceManager>()?.GetMediaStreams(versionId) ?? Array.Empty<MediaStream>();
                var format = Text("format") ?? Text("routeFormat");
                if (!LinkTrackFiles.IsFormat(format) || LinkTracks.PlaceOf(streams, index) is not { } place)
                {
                    return null;
                }

                var part = new SubtitlePart(
                    Argument<long>("startPositionTicks") ?? Argument<long>("routeStartPositionTicks") ?? 0,
                    Argument<long>("endPositionTicks"),
                    Argument<bool>("copyTimestamps") ?? false,
                    Argument<bool>("addVttTimeMap") ?? false);
                return (
                    $"Subtitles/{place.ToString(CultureInfo.InvariantCulture)}/Stream.{format}",
                    part.Values(),
                    MimeTypes.GetMimeType("file." + (string.Equals(format, "js", StringComparison.OrdinalIgnoreCase) ? "json" : format)));
            default:
                return null;
        }

        string? Text(string name) => arguments.TryGetValue(name, out var value) ? value as string : null;

        T? Argument<T>(string name)
            where T : struct => arguments.TryGetValue(name, out var value) && value is T typed ? typed : null;
    }

    /// <summary>Logs that Jellyfin here reads a track after its source could not send it.</summary>
    private void LeftHere(string serverName, LinkEntry link, string why)
        => _logger.LogWarning(
            "Zooid track: this server reads {Path}, since '{Server}' failed ({Reason})",
            FormatUtilities.SanitizeForLog(Path.GetFileNameWithoutExtension(link.LinkPath), 120),
            FormatUtilities.SanitizeForLog(serverName),
            FormatUtilities.SanitizeForLog(why, 100));
}
