using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Zooid.Models.Configuration;
using Jellyfin.Plugin.Zooid.Services.Queue;
using Jellyfin.Plugin.Zooid.Utilities;

namespace Jellyfin.Plugin.Zooid.Services.History;

/// <summary>
/// Translates a file's path between a connection and this server through the library mappings.
/// </summary>
public static class HistoryPaths
{
    /// <summary>
    /// Lists where a connection's file may sit on this server, one path for each folder its mapping fills.
    /// </summary>
    /// <param name="server">The connection's entry.</param>
    /// <param name="sourcePath">The file's path on the connection.</param>
    /// <returns>The paths, or none when no mapping holds the file.</returns>
    public static IReadOnlyList<string> Here(SourceServer server, string sourcePath)
        => HintMapping.FindBySourcePath(server, sourcePath) is { } mapping
            ? mapping.LocalRoots().Select(root => PathUtilities.TranslatePath(sourcePath, mapping.SourceRootFor(sourcePath), root)).ToList()
            : Array.Empty<string>();

    /// <summary>
    /// Lists where this server's file may sit on a connection, one path for each folder its mapping takes.
    /// </summary>
    /// <param name="server">The connection's entry.</param>
    /// <param name="localPath">The file's path on this server.</param>
    /// <returns>The paths, or none when no mapping holds the file.</returns>
    public static IReadOnlyList<string> There(SourceServer server, string localPath)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentException.ThrowIfNullOrEmpty(localPath);
        var held = server.GetEnabledLibraryMappings()
            .SelectMany(m => m.LocalRoots().Select(root => (Mapping: m, Root: root)))
            .Where(p => HintMapping.IsUnder(localPath, p.Root))
            .OrderByDescending(p => p.Root.Length)
            .FirstOrDefault();
        return held.Mapping is null
            ? Array.Empty<string>()
            : held.Mapping.SourceRoots().Select(root => PathUtilities.TranslatePath(localPath, held.Root, root)).ToList();
    }
}
