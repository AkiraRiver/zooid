using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// Sends the subtitles and fonts inside one of this server's files to a linking server, through Jellyfin's own actions. Taking a track
/// out of a film reads the whole film, which is quick from this server's disk and slow across a network.
/// </summary>
[PluginService(ServiceLifetime.Singleton)]
public sealed partial class LinkTrackFiles
{
    private readonly JellyfinActions _actions;
    private readonly IMediaSourceManager _mediaSources;

    /// <summary>
    /// Initializes a new instance of the <see cref="LinkTrackFiles"/> class.
    /// </summary>
    /// <param name="actions">Runs Jellyfin's actions.</param>
    /// <param name="mediaSources">Reads the item's tracks.</param>
    public LinkTrackFiles(JellyfinActions actions, IMediaSourceManager mediaSources)
    {
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(mediaSources);
        _actions = actions;
        _mediaSources = mediaSources;
    }

    /// <summary>Whether text is a subtitle format's name, and so safe in a path.</summary>
    /// <param name="format">The text.</param>
    /// <returns><c>true</c> when it is.</returns>
    public static bool IsFormat(string? format) => format is not null && FormatName().IsMatch(format);

    /// <summary>Writes a subtitle inside the file as the answer.</summary>
    /// <param name="context">The signed request that asks for it.</param>
    /// <param name="itemId">The item, which the caller has checked.</param>
    /// <param name="place">The subtitle's place among the tracks inside the file.</param>
    /// <param name="format">The format to send, which the caller has checked.</param>
    /// <param name="part">Which part of the subtitle to send, and how.</param>
    /// <param name="playsAs">The connection's Plays as user, or null for none.</param>
    /// <returns><c>true</c> once the answer is written, or <c>false</c> when there is no such subtitle.</returns>
    public async Task<bool> SubtitleAsync(HttpContext context, Guid itemId, int place, string format, SubtitlePart part, Guid? playsAs)
    {
        ArgumentNullException.ThrowIfNull(part);
        var streams = _mediaSources.GetMediaStreams(itemId);
        if (LinkTracks.IndexAt(streams, place) is not { } index || !streams.Any(stream => stream.Index == index && stream.Type == MediaStreamType.Subtitle))
        {
            return false;
        }

        var (item, number) = (itemId.ToString("N", CultureInfo.InvariantCulture), index.ToString(CultureInfo.InvariantCulture));
        var values = new RouteValueDictionary { ["routeItemId"] = item, ["routeMediaSourceId"] = item, ["routeIndex"] = number, ["routeFormat"] = format };
        return await _actions.RunAsync(context, "Subtitle", "GetSubtitle", values, $"/Videos/{item}/{item}/Subtitles/{number}/Stream.{format}", LinkTranscodeQuery.Write(part.Values()), playsAs).ConfigureAwait(false);
    }

    /// <summary>Writes a file attached inside the file, such as a font, as the answer.</summary>
    /// <param name="context">The signed request that asks for it.</param>
    /// <param name="itemId">The item, which the caller has checked.</param>
    /// <param name="index">The attachment's index, which is the same on both servers.</param>
    /// <param name="playsAs">The connection's Plays as user, or null for none.</param>
    /// <returns><c>true</c> once the answer is written.</returns>
    public Task<bool> AttachmentAsync(HttpContext context, Guid itemId, int index, Guid? playsAs)
    {
        var (item, number) = (itemId.ToString("N", CultureInfo.InvariantCulture), index.ToString(CultureInfo.InvariantCulture));
        var values = new RouteValueDictionary { ["videoId"] = item, ["mediaSourceId"] = item, ["index"] = number };
        return _actions.RunAsync(context, "VideoAttachments", "GetAttachment", values, $"/Videos/{item}/{item}/Attachments/{number}", string.Empty, playsAs);
    }

    [GeneratedRegex("^[A-Za-z0-9]{2,8}$", RegexOptions.CultureInvariant)]
    private static partial Regex FormatName();
}
