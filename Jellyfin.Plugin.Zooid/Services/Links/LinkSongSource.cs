using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// Gives Jellyfin the address behind a linked song. Jellyfin follows a .strm only for video, and for a song it
/// would play the .strm itself, so <see cref="LinkPlaybackFilter"/> has every request for a song name this source.
/// </summary>
public sealed class LinkSongSource : IMediaSourceProvider
{
    private readonly ILinkRegistry _links;
    private readonly LinkFiles _files;

    /// <summary>
    /// Initializes a new instance of the <see cref="LinkSongSource"/> class.
    /// </summary>
    /// <param name="links">Tells which paths are this server's links.</param>
    /// <param name="files">Builds the address a link points at.</param>
    public LinkSongSource(ILinkRegistry links, LinkFiles files)
    {
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(files);
        _links = links;
        _files = files;
    }

    /// <summary>The ID of the source a linked song plays from, which is never the item's own, since that one is the .strm.</summary>
    /// <param name="itemId">The song's item here.</param>
    /// <returns>The ID, in the form Jellyfin compares.</returns>
    public static string IdFor(Guid itemId)
        => new Guid(SHA256.HashData(itemId.ToByteArray()).AsSpan(0, 16)).ToString("N", CultureInfo.InvariantCulture);

    /// <inheritdoc />
    public Task<IEnumerable<MediaSourceInfo>> GetMediaSources(BaseItem item, CancellationToken cancellationToken)
    {
        if (item is not Audio song || item is AudioBook
            || song.Path is not { } path || !path.EndsWith(LinkPaths.Extension, StringComparison.OrdinalIgnoreCase)
            || _links.Find(path) is not { IsSong: true } link
            || song.GetMediaSources(false) is not [{ } source, ..])
        {
            return Task.FromResult(Enumerable.Empty<MediaSourceInfo>());
        }

        source.Id = IdFor(song.Id);
        source.Path = _files.UrlFor(link.LinkId, song: true);
        source.Protocol = MediaProtocol.Http;
        source.IsRemote = true;
        source.Size = link.Size > 0 ? link.Size : null;
        return Task.FromResult<IEnumerable<MediaSourceInfo>>(new[] { source });
    }

    /// <inheritdoc />
    public Task<ILiveStream> OpenMediaSource(string openToken, List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken)
        => throw new NotSupportedException("A linked song is read at its address and is never opened as a live stream.");
}
