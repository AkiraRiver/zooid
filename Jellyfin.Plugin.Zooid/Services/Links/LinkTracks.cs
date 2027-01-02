using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// Names a track inside a link's file the same way on both servers. Each server numbers its tracks around its own files beside the
/// film, so the index of a track can differ, and its place among the tracks inside the file cannot.
/// </summary>
public static class LinkTracks
{
    private const string BesidePrefix = "beside:";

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

    /// <summary>Names a subtitle file beside a link so its source can find the same one, which the link got it from.</summary>
    /// <param name="streams">The link's tracks.</param>
    /// <param name="index">The subtitle's index.</param>
    /// <returns>The name, or null when the track is no subtitle file or its name could not cross.</returns>
    public static string? NameBeside(IReadOnlyList<MediaStream> streams, int index)
    {
        ArgumentNullException.ThrowIfNull(streams);
        if (streams.FirstOrDefault(s => s.Index == index && s.Type == MediaStreamType.Subtitle && s.IsExternal) is not { } wanted)
        {
            return null;
        }

        var kind = KindOf(wanted);
        var name = BesidePrefix + Beside(streams, kind).IndexOf(wanted).ToString(CultureInfo.InvariantCulture) + ":" + kind;
        return name.Length <= 100 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '|' or '-' or '_') ? name : null;
    }

    /// <summary>Finds the subtitle file a linking server named.</summary>
    /// <param name="streams">The file's tracks on this server.</param>
    /// <param name="name">The name from <see cref="NameBeside"/>.</param>
    /// <returns>The subtitle's index here, or null when there is none like it.</returns>
    public static int? FindBeside(IReadOnlyList<MediaStream> streams, string name)
    {
        ArgumentNullException.ThrowIfNull(streams);
        ArgumentNullException.ThrowIfNull(name);
        var parts = name.Split(':', 3);
        return parts.Length == 3 && parts[0] + ":" == BesidePrefix && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var place)
            ? Beside(streams, parts[2]).ElementAtOrDefault(place)?.Index
            : null;
    }

    private static List<MediaStream> Beside(IReadOnlyList<MediaStream> streams, string kind)
        => streams.Where(s => s.Type == MediaStreamType.Subtitle && s.IsExternal && KindOf(s) == kind).ToList();

    private static string KindOf(MediaStream stream)
        => $"{stream.Language}|{stream.Codec}|{(stream.IsForced ? "f" : string.Empty)}{(stream.IsHearingImpaired ? "h" : string.Empty)}".ToUpperInvariant();
}
