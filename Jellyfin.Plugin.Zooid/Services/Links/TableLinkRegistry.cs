using System;
using System.Collections.Concurrent;
using Jellyfin.Plugin.Zooid.Models.ContentSync;
using Jellyfin.Plugin.Zooid.Services.ContentSync.Tables;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// This server's links, read from the content sync table. Lookups run on every path miss, so the table
/// is read once into a snapshot. A link just written is added to it, and it is read again only after a link is removed or the table has changed.
/// </summary>
[PluginService(ServiceLifetime.Singleton, ServiceType = typeof(ILinkRegistry))]
public sealed class TableLinkRegistry : ILinkRegistry
{
    /// <summary>How long a snapshot is kept while the table is being written, since a sync writes it many times a second.</summary>
    private static readonly TimeSpan ReadAgain = TimeSpan.FromSeconds(30);

    /// <summary>How long a snapshot of a table nobody wrote is kept, in case the database itself was replaced.</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    private readonly IServiceProvider _services;
    private readonly object _loadLock = new();
    private volatile LoadedLinks? _snapshot;

    /// <summary>
    /// Initializes a new instance of the <see cref="TableLinkRegistry"/> class.
    /// </summary>
    /// <param name="services">Resolves the content sync table on first use.</param>
    public TableLinkRegistry(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    /// <inheritdoc />
    public string? LinkPathFor(string copiedPath)
    {
        var candidate = LinkPaths.LinkPathFor(copiedPath);
        return candidate is not null
            && Snapshot().TryGetValue(candidate, out var entry)
            && string.Equals(entry.CopiedPath, copiedPath, StringComparison.OrdinalIgnoreCase)
                ? entry.LinkPath
                : null;
    }

    /// <inheritdoc />
    public string? CopiedPathFor(string linkPath) => Find(linkPath)?.CopiedPath;

    /// <inheritdoc />
    public LinkEntry? Find(string linkPath)
        => !string.IsNullOrEmpty(linkPath)
            && linkPath.EndsWith(LinkPaths.Extension, StringComparison.OrdinalIgnoreCase)
            && Snapshot().TryGetValue(linkPath, out var entry)
                ? entry
                : null;

    /// <inheritdoc />
    public void Written(SyncItem row)
    {
        ArgumentNullException.ThrowIfNull(row);

        // A read in progress may have missed the row, so it is added once that read is in place.
        lock (_loadLock)
        {
            if (_snapshot is { } loaded)
            {
                Add(loaded.ByLinkPath, row);
            }
        }
    }

    /// <inheritdoc />
    public void Invalidate() => _snapshot = null;

    /// <summary>Gets the links in memory now.</summary>
    public int Loaded => _snapshot?.ByLinkPath.Count ?? 0;

    /// <summary>
    /// Returns the links by path, reading the table again under a lock when it has changed, so readers of a fresh snapshot never wait on the database.
    /// </summary>
    private ConcurrentDictionary<string, LinkEntry> Snapshot()
    {
        if (_snapshot is { } current && Holds(current))
        {
            return current.ByLinkPath;
        }

        lock (_loadLock)
        {
            if (_snapshot is { } loaded && Holds(loaded))
            {
                return loaded.ByLinkPath;
            }

            // Counted before the read, so a write during it is not taken as read.
            var table = _services.GetRequiredService<ContentSyncTableManager>();
            var writes = table.Writes;

            // A failed read is retried on the next lookup, never stored as no links.
            if (table.TryGetLinks() is not { } rows)
            {
                return _snapshot?.ByLinkPath ?? new ConcurrentDictionary<string, LinkEntry>(StringComparer.OrdinalIgnoreCase);
            }

            var byLinkPath = new ConcurrentDictionary<string, LinkEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                Add(byLinkPath, row);
            }

            _snapshot = new LoadedLinks(byLinkPath, writes) { CheckedAt = DateTime.UtcNow, LoadedAt = DateTime.UtcNow };
            return byLinkPath;
        }
    }

    /// <summary>Whether a snapshot still says what the table does, give or take <see cref="ReadAgain"/>.</summary>
    private bool Holds(LoadedLinks snapshot)
    {
        var now = DateTime.UtcNow;
        if (now - snapshot.CheckedAt < ReadAgain)
        {
            return true;
        }

        if (now - snapshot.LoadedAt >= MaxAge || _services.GetRequiredService<ContentSyncTableManager>().Writes != snapshot.Writes)
        {
            return false;
        }

        snapshot.CheckedAt = now;
        return true;
    }

    private static void Add(ConcurrentDictionary<string, LinkEntry> byLinkPath, SyncItem row)
    {
        if (LinkPaths.CopiedPathOf(row) is { } copied)
        {
            byLinkPath[row.LocalPath!] = new LinkEntry(row.LocalPath!, copied, row.SourceItemId, row.ServerKey, row.SourceSize);
        }
    }

    /// <summary>The links read from the table, and how often it had been written by then.</summary>
    private sealed record LoadedLinks(ConcurrentDictionary<string, LinkEntry> ByLinkPath, long Writes)
    {
        /// <summary>Gets when the table was read.</summary>
        public required DateTime LoadedAt { get; init; }

        /// <summary>Gets or sets when the table was last found unchanged.</summary>
        public DateTime CheckedAt { get; set; }
    }
}
