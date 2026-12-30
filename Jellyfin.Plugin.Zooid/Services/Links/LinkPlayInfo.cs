using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Siphonophore.Stolon;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// Makes sure a link has its media info before it plays. Jellyfin refreshes and probes every .strm each time it is played, and a probe of
/// a link reads the film across the network. A link's media info comes from its source, so nothing is left to find.
/// </summary>
[PluginService(ServiceLifetime.Singleton)]
public sealed class LinkPlayInfo
{
    private readonly ILinkRegistry _links;
    private readonly LinkMediaInfo _mediaInfo;
    private readonly LinkProbe _probe;
    private readonly ILogger<LinkPlayInfo> _logger;
    private readonly ConcurrentDictionary<Guid, Lazy<Task<bool>>> _asking = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="LinkPlayInfo"/> class.
    /// </summary>
    /// <param name="links">Tells which paths are this server's links.</param>
    /// <param name="mediaInfo">Takes a link's media info from its source.</param>
    /// <param name="probe">Takes the link's images later, so a play never waits on them.</param>
    /// <param name="logger">Writes log entries.</param>
    public LinkPlayInfo(ILinkRegistry links, LinkMediaInfo mediaInfo, LinkProbe probe, ILogger<LinkPlayInfo> logger)
    {
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(mediaInfo);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(logger);
        _links = links;
        _mediaInfo = mediaInfo;
        _probe = probe;
        _logger = logger;
    }

    /// <summary>Gets how long a play waits for the source's media info before Jellyfin probes the link after all.</summary>
    public static TimeSpan AskLimit { get; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Whether an item is a link with its media info saved, asking its source once when it has none.
    /// </summary>
    /// <param name="item">The item about to play.</param>
    /// <param name="streams">Reads the tracks saved for an item.</param>
    /// <returns><c>true</c> when Jellyfin has nothing to probe.</returns>
    public async Task<bool> ReadyAsync(BaseItem item, Func<Guid, IReadOnlyList<MediaStream>> streams)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(streams);
        if (item is not Video || item.Path is not { } path || !path.EndsWith(LinkPaths.Extension, StringComparison.OrdinalIgnoreCase) || _links.Find(path) is not { } link)
        {
            return false;
        }

        if (!LinkMediaInfo.Lacks(item) && streams(item.Id).Any(stream => stream.Type == MediaStreamType.Video))
        {
            return true;
        }

        // A player asks for several things at once, and one answer serves them all.
        var asking = _asking.GetOrAdd(item.Id, _ => new Lazy<Task<bool>>(() => AskAsync(item, link)));
        try
        {
            return await asking.Value.ConfigureAwait(false);
        }
        finally
        {
            _asking.TryRemove(new KeyValuePair<Guid, Lazy<Task<bool>>>(item.Id, asking));
        }
    }

    private async Task<bool> AskAsync(BaseItem item, LinkEntry link)
    {
        using var deadline = new CancellationTokenSource(AskLimit);
        try
        {
            if (!await _mediaInfo.ShipAsync(item, link, false, deadline.Token).ConfigureAwait(false))
            {
                return false;
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("The source of the link {Path} took too long to give its media info, so the link is probed", FormatUtilities.SanitizeForLog(link.LinkPath));
            return false;
        }

        _probe.Track(item);
        return true;
    }
}
