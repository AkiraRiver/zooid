using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// Names a track inside a link's file the same way on both servers. Each server numbers its tracks around its own files beside the
/// film, so the index of a track can differ, and its place among the tracks inside the file cannot.
/// </summary>
public static class LinkTracks
{
    /// <summary>The place of a track among those inside the file.</summary>
    /// <param name="streams">The item's tracks on this server.</param>
    /// <param name="index">The track's index on this server.</param>
    /// <returns>The place, or null when no track inside the file has that index.</returns>
    public static int? PlaceOf(IEnumerable<MediaStream> streams, int index)
    {
        var place = Inside(streams).FindIndex(stream => stream.Index == index);
        return place < 0 ? null : place;
    }

    /// <summary>The index on this server of the track at a place among those inside the file.</summary>
    /// <param name="streams">The item's tracks on this server.</param>
    /// <param name="place">The place, from <see cref="PlaceOf"/> on the other server.</param>
    /// <returns>The index, or null when the file has no such track.</returns>
    public static int? IndexAt(IEnumerable<MediaStream> streams, int place)
        => Inside(streams).ElementAtOrDefault(place)?.Index;

    private static List<MediaStream> Inside(IEnumerable<MediaStream> streams)
    {
        ArgumentNullException.ThrowIfNull(streams);
        return streams.Where(stream => !stream.IsExternal).OrderBy(stream => stream.Index).ToList();
    }
}
