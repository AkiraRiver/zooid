using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// Moves an HLS playlist between two servers. The source leaves its own query out of every segment's address, and the linking
/// server puts its player's query in, so neither server's values reach the other's side.
/// </summary>
public static partial class LinkTranscodePlaylist
{
    private const string MapStart = "#EXT-X-MAP:URI=\"";

    /// <summary>Writes each segment's address again with one query, followed by the segment's own start and length.</summary>
    /// <param name="playlist">The playlist to read.</param>
    /// <param name="query">The query to give each segment, with its question mark, or empty for none.</param>
    /// <returns>The playlist, or null when a line is not one Jellyfin writes in a playlist of a whole file.</returns>
    public static string? WithQuery(string? playlist, string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (playlist is null || !playlist.StartsWith("#EXTM3U", StringComparison.Ordinal))
        {
            return null;
        }

        var start = query.Length > 1 ? query + "&" : "?";
        var written = new StringBuilder(playlist.Length);
        foreach (var raw in playlist.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith(MapStart, StringComparison.Ordinal) && line.EndsWith('"'))
            {
                if (Segment(line[MapStart.Length..^1], start) is not { } map)
                {
                    return null;
                }

                written.Append(MapStart).Append(map).Append("\"\n");
            }
            else if (line[0] == '#')
            {
                // Any other tag with an address would send the player somewhere this server did not choose.
                if (line.Contains("URI=", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                written.Append(line).Append('\n');
            }
            else if (Segment(line, start) is { } segment)
            {
                written.Append(segment).Append('\n');
            }
            else
            {
                return null;
            }
        }

        return written.ToString();
    }

    /// <summary>
    /// Leaves out of a master playlist what the video is said to be. For a user who may not transcode here Jellyfin writes the file's
    /// own format there, and a player that cannot play that one would turn down the source's transcode unseen.
    /// </summary>
    /// <param name="playlist">Jellyfin's master playlist.</param>
    /// <returns>The playlist, which plays the same.</returns>
    public static string WithoutFormat(string playlist)
    {
        ArgumentNullException.ThrowIfNull(playlist);
        return string.Join('\n', playlist.Split('\n').Select(line => line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal) ? Format().Replace(line, string.Empty).TrimEnd('\r', ',') + (line.EndsWith('\r') ? "\r" : string.Empty) : line));
    }

    /// <summary>One segment's address with the query, or null when it is not a segment's address.</summary>
    private static string? Segment(string address, string start)
        => SegmentAddress().Match(address) is { Success: true } match
            ? $"{match.Groups["path"].Value}{start}{LinkTranscodeQuery.StartKey}={match.Groups["at"].Value}&{LinkTranscodeQuery.LengthKey}={match.Groups["for"].Value}"
            : null;

    [GeneratedRegex("(?<=[:,])(?:CODECS|SUPPLEMENTAL-CODECS|VIDEO-RANGE|RESOLUTION|FRAME-RATE)=(?:\"[^\"]*\"|[^,\\r]*),?", RegexOptions.CultureInvariant)]
    private static partial Regex Format();

    [GeneratedRegex(@"^(?<path>hls1/main/-?\d{1,9}\.(ts|mp4))\?(.*&)?runtimeTicks=(?<at>\d{1,19})&actualSegmentLengthTicks=(?<for>\d{1,19})$", RegexOptions.CultureInvariant)]
    private static partial Regex SegmentAddress();
}
