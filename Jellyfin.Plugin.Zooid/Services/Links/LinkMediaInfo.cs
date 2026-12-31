using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Zooid.Configuration;
using Jellyfin.Plugin.Zooid.Models.Peer;
using Jellyfin.Plugin.Zooid.Services.Clients;
using Jellyfin.Plugin.Zooid.Services.Configuration;
using Jellyfin.Plugin.Zooid.Services.Connections;
using Jellyfin.Plugin.Zooid.Utilities;
using Siphonophore.Stolon;
using MediaBrowser.Controller.Chapters;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Trickplay;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// Gives a link the media info its source already holds for the file, saved the way Jellyfin's own probe
/// saves it, so the link shows its details without being probed across the network. It also takes the
/// chapter images and trickplay tiles the source made, since Jellyfin makes neither for a .strm.
/// </summary>
[PluginService(ServiceLifetime.Singleton)]
public sealed class LinkMediaInfo
{
    /// <summary>The most one image from the source may weigh, far above a trickplay tile.</summary>
    private const long MaxImageBytes = 32L * 1024 * 1024;

    /// <summary>The most streams a source's answer is taken for, as with each limit below, since a real file is far inside them.</summary>
    private const int MaxStreams = 200;
    private const int MaxChapters = 500;
    private const int MaxTrickplaySets = 8;
    private const int MaxTilesPerSet = 5000;
    private const int MaxTextLength = 400;
    private const int MaxNames = 100;

    private readonly IServiceProvider _services;
    private readonly ILibraryManager _libraryManager;
    private readonly IPluginConfigurationManager _configManager;
    private readonly ISourceServerClientFactory _clientFactory;
    private readonly ILogger<LinkMediaInfo> _logger;
    private readonly Lazy<Stores?> _stores;

    /// <summary>
    /// Initializes a new instance of the <see cref="LinkMediaInfo"/> class.
    /// </summary>
    /// <param name="services">Resolves Jellyfin's media info stores on first use.</param>
    /// <param name="libraryManager">Reads where a library keeps its trickplay images.</param>
    /// <param name="configManager">Reads the plugin configuration.</param>
    /// <param name="clientFactory">Builds clients for other servers.</param>
    /// <param name="logger">Writes log entries.</param>
    public LinkMediaInfo(
        IServiceProvider services,
        ILibraryManager libraryManager,
        IPluginConfigurationManager configManager,
        ISourceServerClientFactory clientFactory,
        ILogger<LinkMediaInfo> logger)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(libraryManager);
        ArgumentNullException.ThrowIfNull(configManager);
        ArgumentNullException.ThrowIfNull(clientFactory);
        ArgumentNullException.ThrowIfNull(logger);
        _services = services;
        _libraryManager = libraryManager;
        _configManager = configManager;
        _clientFactory = clientFactory;
        _logger = logger;
        _stores = new Lazy<Stores?>(FindStores);
    }

    /// <summary>What is read of a song on its source.</summary>
    private static readonly Jellyfin.Sdk.Generated.Models.ItemFields[] SongFields =
    {
        Jellyfin.Sdk.Generated.Models.ItemFields.Genres,
        Jellyfin.Sdk.Generated.Models.ItemFields.ProviderIds
    };

    /// <summary>Whether a link's item has no media info yet. A song with no artist and no album lacks its details too.</summary>
    /// <param name="item">The link's item here.</param>
    /// <returns><c>true</c> when it has none.</returns>
    public static bool Lacks(BaseItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.RunTimeTicks is null or <= 0
            || (item is Audio song && song.Artists.Count == 0 && song.AlbumArtists.Count == 0 && string.IsNullOrEmpty(song.Album));
    }

    /// <summary>
    /// The streams to save for a link, the ones inside the source's file between this server's own external
    /// audio and its other external files, numbered in the order Jellyfin's probe saves them. Any path or
    /// address a source's stream carries is dropped, since it names nothing on this server.
    /// </summary>
    /// <param name="local">The streams the link's item has now.</param>
    /// <param name="shipped">The streams the source holds for the file.</param>
    /// <returns>The streams, renumbered.</returns>
    public static List<MediaStream> Merge(IReadOnlyList<MediaStream> local, IReadOnlyList<MediaStream> shipped)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(shipped);
        var inside = shipped.Where(s => s is not null && !s.IsExternal).Take(MaxStreams).ToList();
        foreach (var stream in inside)
        {
            stream.Path = null;
            stream.DeliveryUrl = null;
            stream.IsExternalUrl = null;
            stream.Codec = Short(stream.Codec);
            stream.Language = Short(stream.Language);
            stream.Title = Short(stream.Title);
            stream.Comment = Short(stream.Comment);
        }

        var merged = local.Where(s => s.IsExternal && s.Type == MediaStreamType.Audio)
            .Concat(inside)
            .Concat(local.Where(s => s.IsExternal && s.Type != MediaStreamType.Audio))
            .ToList();
        for (var i = 0; i < merged.Count; i++)
        {
            merged[i].Index = i;
        }

        return merged;
    }

    /// <summary>Cuts text from the source to the longest length saved.</summary>
    private static string? Short(string? text)
        => text is { Length: > MaxTextLength } ? text[..MaxTextLength] : text;

    /// <summary>
    /// Asks a link's own server for the file's media info and saves it on the link's item. Returns
    /// <c>false</c> when the server could not give it, so the caller can fall back to probing the file.
    /// </summary>
    /// <param name="item">The link's item here.</param>
    /// <param name="link">The link whose server is asked.</param>
    /// <param name="cancellationToken">Cancels the asking and the saving.</param>
    /// <returns><c>true</c> when the item now has the source's media info.</returns>
    public Task<bool> ShipAsync(BaseItem item, LinkEntry link, CancellationToken cancellationToken)
        => ShipAsync(item, link, true, cancellationToken);

    /// <summary>Asks for a link's media info as <see cref="ShipAsync(BaseItem, LinkEntry, CancellationToken)"/> does, with or without images.</summary>
    /// <param name="item">The link's item here.</param>
    /// <param name="link">The link whose server is asked.</param>
    /// <param name="images">Whether to take the source's chapter images and trickplay tiles too, which can take a while.</param>
    /// <param name="cancellationToken">Cancels the asking and the saving.</param>
    /// <returns><c>true</c> when the item now has the source's media info.</returns>
    public async Task<bool> ShipAsync(BaseItem item, LinkEntry link, bool images, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(link);
        if (_configManager.Configuration.FindServer(link.ServerKey) is not { IsEnabled: true, IsConfigured: true } server)
        {
            return false;
        }

        // Any failure leaves the link to the probe, so only cancellation gets out.
        try
        {
            using var client = _clientFactory.Create(server);
            var answer = await client.DescribeLinksAsync(
                new PeerLinkDescribeRequest { ItemIds = { link.LinkId }, Details = true },
                cancellationToken).ConfigureAwait(false);
            return answer?.Items.FirstOrDefault() is { Exists: true } description
                && await ApplyAsync(item, description, images ? client : null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Could not take the media info for the link {Path} from '{Server}'", FormatUtilities.SanitizeForLog(link.LinkPath), server.DisplayName);
            return false;
        }
    }

    /// <summary>
    /// Saves the source's media info for a file on the link's item, and takes the source's chapter
    /// images and trickplay tiles when that setting is on. Returns <c>false</c> when the answer holds nothing to save.
    /// </summary>
    /// <param name="item">The link's item here.</param>
    /// <param name="description">The source's answer for the file.</param>
    /// <param name="client">The source, for its images, or null to take none.</param>
    /// <param name="cancellationToken">Cancels the saving and the image downloads.</param>
    /// <returns><c>true</c> when the media info was saved.</returns>
    public async Task<bool> ApplyAsync(BaseItem item, PeerLinkDescription description, SourceServerClient? client, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(description);
        if (item is Audio song and not AudioBook)
        {
            return await ApplySongAsync(song, description, client, cancellationToken).ConfigureAwait(false);
        }

        if (item is not Video video || !description.HasDetails || description.RunTimeTicks is not > 0 || description.Streams is not { Count: > 0 }
            || _stores.Value is not { } stores)
        {
            return false;
        }

        var streams = Merge(stores.MediaSources.GetMediaStreams(video.Id), description.Streams);
        var picture = streams.FirstOrDefault(s => s.Type == MediaStreamType.Video);
        video.RunTimeTicks = description.RunTimeTicks;
        video.Container = description.Container;
        video.TotalBitrate = description.TotalBitrate;
        video.Height = picture?.Height ?? 0;
        video.Width = picture?.Width ?? 0;
        video.DefaultVideoStreamIndex = picture?.Index;
        video.HasSubtitles = streams.Any(s => s.Type == MediaStreamType.Subtitle);
        stores.Streams.SaveMediaStreams(video.Id, streams, cancellationToken);
        stores.Attachments.SaveMediaAttachments(video.Id, description.Attachments ?? new List<MediaAttachment>(), cancellationToken);
        await video.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, cancellationToken).ConfigureAwait(false);

        var takeImages = client is not null && _configManager.Configuration.TakeLinkImagesFromSource;
        var chapters = new List<ChapterInfo>();
        for (var i = 0; i < Math.Min(description.Chapters?.Count ?? 0, MaxChapters); i++)
        {
            var from = description.Chapters![i];
            if (from.StartPositionTicks >= video.RunTimeTicks)
            {
                continue;
            }

            var chapter = new ChapterInfo { StartPositionTicks = from.StartPositionTicks, Name = Short(from.Name) };
            if (takeImages && from.HasImage)
            {
                var path = stores.Paths.GetChapterImagePath(video, from.StartPositionTicks);
                if (File.Exists(path) || await FetchImageAsync(client!, description.ItemId, "Chapter", i, 0, path, cancellationToken).ConfigureAwait(false))
                {
                    chapter.ImagePath = path;
                    chapter.ImageDateModified = File.GetLastWriteTimeUtc(path);
                }
            }

            chapters.Add(chapter);
        }

        stores.Chapters.SaveChapters(video, chapters);
        if (takeImages)
        {
            await TakeTrickplayAsync(stores.Trickplay, client!, video, description, cancellationToken).ConfigureAwait(false);
        }

        _logger.LogDebug("Took the media info for the link {Path} from its source", FormatUtilities.SanitizeForLog(video.Path));
        return true;
    }

    /// <summary>
    /// Saves a song's media info with the artists, album, and other details its source holds, since
    /// Jellyfin reads those from the tags inside a file and a .strm has none.
    /// </summary>
    private async Task<bool> ApplySongAsync(Audio song, PeerLinkDescription description, SourceServerClient? client, CancellationToken cancellationToken)
    {
        if (!description.HasDetails || description.RunTimeTicks is not > 0 || description.Streams is not { Count: > 0 }
            || client is null || !Guid.TryParse(description.ItemId, out var sourceId) || _stores.Value is not { } stores)
        {
            return false;
        }

        var found = (await client.GetItemsByIdsAsync(new[] { sourceId }, SongFields, cancellationToken: cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        if (found is null)
        {
            return false;
        }

        var streams = Merge(stores.MediaSources.GetMediaStreams(song.Id), description.Streams);
        song.RunTimeTicks = description.RunTimeTicks;
        song.Container = Short(description.Container);
        song.TotalBitrate = description.TotalBitrate;
        if (!song.IsLocked)
        {
            Describe(song, found);
        }

        stores.Streams.SaveMediaStreams(song.Id, streams, cancellationToken);
        await song.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, cancellationToken).ConfigureAwait(false);
        if (!song.IsLocked && !song.LockedFields.Contains(MetadataField.Cast))
        {
            await _libraryManager.UpdatePeopleAsync(song, PeopleOf(song), cancellationToken).ConfigureAwait(false);
        }

        if (_configManager.Configuration.TakeLinkImagesFromSource)
        {
            await TakeCoverAsync(song, sourceId, client, cancellationToken).ConfigureAwait(false);
        }

        RefreshAlbum(song);
        _logger.LogDebug("Took the media info and details for the song link {Path} from its source", FormatUtilities.SanitizeForLog(song.Path));
        return true;
    }

    /// <summary>Copies a source's details onto a song, bounded, and leaves out whatever the source does not know.</summary>
    private static void Describe(Audio song, Jellyfin.Sdk.Generated.Models.BaseItemDto from)
    {
        if (!string.IsNullOrWhiteSpace(from.Name) && !song.LockedFields.Contains(MetadataField.Name))
        {
            song.Name = Short(from.Name);
        }

        song.Album = Short(from.Album) ?? song.Album;
        song.Artists = Names(from.Artists) ?? song.Artists;
        song.AlbumArtists = Names(from.AlbumArtists?.Select(a => a.Name)) ?? song.AlbumArtists;
        song.IndexNumber = from.IndexNumber ?? song.IndexNumber;
        song.ParentIndexNumber = from.ParentIndexNumber ?? song.ParentIndexNumber;
        song.ProductionYear = from.ProductionYear ?? song.ProductionYear;
        song.PremiereDate = from.PremiereDate?.UtcDateTime ?? song.PremiereDate;
        song.NormalizationGain = from.NormalizationGain ?? song.NormalizationGain;
        if (!song.LockedFields.Contains(MetadataField.Genres))
        {
            song.Genres = Names(from.Genres) ?? song.Genres;
        }

        foreach (var (provider, value) in from.ProviderIds?.AdditionalData ?? new Dictionary<string, object>())
        {
            if (MediaItemUtilities.UnwrapKiotaPrimitive(value) is { Length: > 0 and <= MaxTextLength } id)
            {
                song.SetProviderId(provider, id);
            }
        }
    }

    /// <summary>The names in a source's list, bounded, or null when it holds none.</summary>
    private static string[]? Names(IEnumerable<string?>? names)
        => names?.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => Short(n)!).Distinct(StringComparer.Ordinal).Take(MaxNames).ToArray() is { Length: > 0 } some ? some : null;

    /// <summary>The people Jellyfin lists for a song, its album artists and artists.</summary>
    private static List<PersonInfo> PeopleOf(Audio song)
        => song.AlbumArtists.Select(n => new PersonInfo { Name = n, Type = PersonKind.AlbumArtist })
            .Concat(song.Artists.Select(n => new PersonInfo { Name = n, Type = PersonKind.Artist }))
            .ToList();

    /// <summary>Takes the cover inside a song from its source. A song without one shows its album's.</summary>
    private async Task TakeCoverAsync(Audio song, Guid sourceId, SourceServerClient client, CancellationToken cancellationToken)
    {
        if (song.HasImage(ImageType.Primary) || _services.GetService<IProviderManager>() is not { } providers)
        {
            return;
        }

        // A cover that cannot be taken leaves the song's details as they are.
        try
        {
            using var response = await client.OpenPrimaryImageAsync(sourceId, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxImageBytes
                || response.Content.Headers.ContentType?.MediaType is not { } mime || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            using var image = new MemoryStream();
            var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (body.ConfigureAwait(false))
            {
                await StreamUtilities.CopyWithIdleTimeoutAsync(new CappedReadStream(body, MaxImageBytes), image, StreamUtilities.DefaultIdleTimeout, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            if (image.Length is 0 or > MaxImageBytes)
            {
                return;
            }

            image.Position = 0;
            await providers.SaveImage(song, image, mime, ImageType.Primary, null, cancellationToken).ConfigureAwait(false);
            await song.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Could not take the cover for the song link {Path} from its source", FormatUtilities.SanitizeForLog(song.Path));
        }
    }

    /// <summary>
    /// Has Jellyfin read an album again when it lacks an artist or a cover its song has, since Jellyfin
    /// fills an album from its songs, and read this one while they were blank.
    /// </summary>
    private void RefreshAlbum(Audio song)
    {
        if (song.AlbumEntity is not { } album
            || (!song.AlbumArtists.Except(album.AlbumArtists, StringComparer.OrdinalIgnoreCase).Any()
                && !song.Artists.Except(album.Artists, StringComparer.OrdinalIgnoreCase).Any()
                && (album.HasImage(ImageType.Primary) || !song.HasImage(ImageType.Primary)))
            || _services.GetService<IProviderManager>() is not { } providers
            || _services.GetService<IFileSystem>() is not { } files)
        {
            return;
        }

        providers.QueueRefresh(
            album.Id,
            new MetadataRefreshOptions(new DirectoryService(files)) { MetadataRefreshMode = MetadataRefreshMode.FullRefresh, ImageRefreshMode = MetadataRefreshMode.FullRefresh },
            RefreshPriority.Low);
    }

    /// <summary>
    /// Finds Jellyfin's own stores for media info. They are looked up when first needed, so a Jellyfin that
    /// lacks one leaves links to the probe rather than stopping this plugin from loading.
    /// </summary>
    private Stores? FindStores()
    {
        if (_services.GetService<IMediaSourceManager>() is { } mediaSources
            && _services.GetService<IMediaStreamRepository>() is { } streams
            && _services.GetService<IMediaAttachmentRepository>() is { } attachments
            && _services.GetService<IChapterManager>() is { } chapters
            && _services.GetService<ITrickplayManager>() is { } trickplay
            && _services.GetService<IPathManager>() is { } paths)
        {
            return new Stores(mediaSources, streams, attachments, chapters, trickplay, paths);
        }

        _logger.LogWarning("This Jellyfin does not offer what is needed to save a link's media info from its source, so links are probed instead");
        return null;
    }

    /// <summary>Jellyfin's own stores for media info.</summary>
    private sealed record Stores(IMediaSourceManager MediaSources, IMediaStreamRepository Streams, IMediaAttachmentRepository Attachments, IChapterManager Chapters, ITrickplayManager Trickplay, IPathManager Paths);

    /// <summary>
    /// Takes the source's trickplay tiles. A set is recorded only once every one of its tiles is here, so a
    /// player never asks for one that is missing.
    /// </summary>
    private async Task TakeTrickplayAsync(ITrickplayManager trickplay, SourceServerClient client, Video video, PeerLinkDescription description, CancellationToken cancellationToken)
    {
        if (description.Trickplay is not { Count: > 0 })
        {
            return;
        }

        var held = await trickplay.GetTrickplayResolutions(video.Id).ConfigureAwait(false);
        var withMedia = _libraryManager.GetLibraryOptions(video)?.SaveTrickplayWithMedia ?? false;
        foreach (var set in description.Trickplay.Take(MaxTrickplaySets))
        {
            // The source's numbers decide how many images are fetched, so unreal ones are skipped.
            if (set is null || set.Width is <= 0 or > 4096 || set.Height is <= 0 or > 4096
                || set.TileWidth is <= 0 or > 100 || set.TileHeight is <= 0 or > 100 || set.Interval <= 0
                || set.TileCount() is 0 or > MaxTilesPerSet || held?.ContainsKey(set.Width) == true)
            {
                continue;
            }

            var folder = trickplay.GetTrickplayDirectory(video, set.TileWidth, set.TileHeight, set.Width, withMedia);
            var complete = true;
            for (var tile = 0; tile < set.TileCount() && complete; tile++)
            {
                complete = await FetchImageAsync(client, description.ItemId, "Trickplay", tile, set.Width, Path.Combine(folder, tile.ToString(CultureInfo.InvariantCulture) + ".jpg"), cancellationToken).ConfigureAwait(false);
            }

            if (!complete)
            {
                _logger.LogDebug("Left the {Width} wide trickplay images for {Path}: the source did not send them all", set.Width, FormatUtilities.SanitizeForLog(video.Path));
                continue;
            }

            await trickplay.SaveTrickplayInfo(new TrickplayInfo
            {
                ItemId = video.Id,
                Width = set.Width,
                Height = set.Height,
                TileWidth = set.TileWidth,
                TileHeight = set.TileHeight,
                ThumbnailCount = set.ThumbnailCount,
                Interval = set.Interval,
                Bandwidth = set.Bandwidth
            }).ConfigureAwait(false);
        }
    }

    /// <summary>Writes one image from the source to a path, whole or not at all, and says whether the source had one.</summary>
    private async Task<bool> FetchImageAsync(SourceServerClient client, string sourceItemId, string kind, int index, int width, string path, CancellationToken cancellationToken)
    {
        var temp = path + ".zooid-tmp";
        try
        {
            using var response = await client.OpenLinkImageAsync(sourceItemId, kind, index, width, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxImageBytes)
            {
                return false;
            }

            if (Path.GetDirectoryName(path) is { Length: > 0 } folder)
            {
                Directory.CreateDirectory(folder);
            }

            var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (body.ConfigureAwait(false))
            {
                var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await using (file.ConfigureAwait(false))
                {
                    await StreamUtilities.CopyWithIdleTimeoutAsync(new CappedReadStream(body, MaxImageBytes), file, StreamUtilities.DefaultIdleTimeout, cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (file.Length == 0 || file.Length > MaxImageBytes)
                    {
                        return false;
                    }
                }
            }

            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not take a {Kind} image from the source", kind);
            return false;
        }
        finally
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A leftover temporary file is replaced the next time the image is taken.
            }
        }
    }
}
