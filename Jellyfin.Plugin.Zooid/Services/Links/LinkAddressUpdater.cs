using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Zooid.Services.ContentSync.Tables;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Siphonophore.Stolon;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// Gives every link this server wrote the address it answers at, in the .strm and in the copy of the address Jellyfin keeps for the item.
/// </summary>
[PluginService(ServiceLifetime.Singleton)]
public sealed class LinkAddressUpdater
{
    private readonly LinkFiles _files;
    private readonly ILinkRegistry _links;
    private readonly ContentSyncTableManager _table;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<LinkAddressUpdater> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LinkAddressUpdater"/> class.
    /// </summary>
    /// <param name="files">Reads and writes link files.</param>
    /// <param name="links">The link registry to refresh after a link changes.</param>
    /// <param name="table">Lists the links.</param>
    /// <param name="libraryManager">Finds the item of a link.</param>
    /// <param name="logger">Writes log entries.</param>
    public LinkAddressUpdater(LinkFiles files, ILinkRegistry links, ContentSyncTableManager table, ILibraryManager libraryManager, ILogger<LinkAddressUpdater> logger)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(libraryManager);
        ArgumentNullException.ThrowIfNull(logger);
        _files = files;
        _links = links;
        _table = table;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <summary>
    /// Rewrites each link that holds another address of this plugin. A missing .strm, a real file, and a .strm someone else wrote are left alone.
    /// </summary>
    /// <param name="cancellationToken">Stops between two links.</param>
    /// <returns>How many links were rewritten.</returns>
    public async Task<int> UpdateAsync(CancellationToken cancellationToken)
    {
        var updated = 0;
        foreach (var row in _table.GetLinks())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var song = LinkPaths.IsSong(row.SourcePath);
            if (row.LocalPath is not { } path || !LinkFiles.IsOwnLink(path) || _files.IsCurrent(path, row.SourceItemId, song))
            {
                continue;
            }

            try
            {
                // The item goes first, so a run that stops between the two finds the link again.
                await UpdateItemAsync(path, _files.UrlFor(row.SourceItemId, song), cancellationToken).ConfigureAwait(false);
                _files.Write(path, row.SourceItemId, replace: true, song);
                updated++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Could not update the address in the link {Path}: {Reason}", FormatUtilities.SanitizeForLog(path), FormatUtilities.SanitizeForLog(ex.Message));
            }
        }

        if (updated > 0)
        {
            _links.Invalidate();
            _logger.LogInformation("Updated the address in {Count} link(s)", updated);
        }

        return updated;
    }

    // Jellyfin reads a video's address from the item, which only a library scan would bring up to date.
    private async Task UpdateItemAsync(string path, string address, CancellationToken cancellationToken)
    {
        if (_libraryManager.FindByPath(path, false) is not { } item || string.Equals(item.ShortcutPath, address, StringComparison.Ordinal))
        {
            return;
        }

        item.ShortcutPath = address;
        await _libraryManager.UpdateItemAsync(item, item.GetParent(), ItemUpdateType.MetadataImport, cancellationToken).ConfigureAwait(false);
    }
}
