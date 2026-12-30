using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// Picks the values of a player's HLS request that shape a transcode, which are all that crosses between two servers.
/// A token, a device, an item, a live stream, and Jellyfin's packed <c>Params</c> value never do.
/// </summary>
public static partial class LinkTranscodeQuery
{
    /// <summary>The query value that holds a segment's start, in ticks.</summary>
    public const string StartKey = "runtimeTicks";

    /// <summary>The query value that holds a segment's length, in ticks.</summary>
    public const string LengthKey = "actualSegmentLengthTicks";

    /// <summary>Gets the values that name a track, which cross as the track's place inside the file. See <see cref="LinkTracks"/>.</summary>
    public static IReadOnlyList<string> Tracks { get; } = new[] { "VideoStreamIndex", "AudioStreamIndex", "SubtitleStreamIndex" };

    private static readonly HashSet<string> Shaping = new(StringComparer.OrdinalIgnoreCase)
    {
        "SegmentContainer", "SegmentLength", "MinSegments", "Context", "CopyTimestamps", "EnableMpegtsM2TsMode", "CpuCoreLimit", "TranscodeReasons",
        "VideoCodec", "VideoStreamIndex", "VideoBitRate", "Width", "Height", "MaxWidth", "MaxHeight", "Framerate", "MaxFramerate", "Profile", "Level",
        "MaxRefFrames", "MaxVideoBitDepth", "RequireAvc", "DeInterlace", "RequireNonAnamorphic", "EnableAutoStreamCopy", "AllowVideoStreamCopy",
        "AudioCodec", "AudioStreamIndex", "AudioBitRate", "AudioSampleRate", "AudioChannels", "MaxAudioChannels", "TranscodingMaxAudioChannels",
        "MaxAudioBitDepth", "AllowAudioStreamCopy", "EnableAudioVbrEncoding",
        "SubtitleStreamIndex", "SubtitleMethod", "SubtitleCodec", "AlwaysBurnInSubtitleWhenTranscoding",
        StartKey, LengthKey
    };

    /// <summary>Picks the values that shape a transcode.</summary>
    /// <param name="query">The query of the request.</param>
    /// <param name="without">The names to leave out as well.</param>
    /// <returns>The values by name, or null when one holds a character no such value has.</returns>
    public static IReadOnlyDictionary<string, string>? Pick(IQueryCollection query, params string[] without)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(without);
        var picked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in query)
        {
            // Jellyfin names a codec's own limits after it, as in h264-level.
            if ((!Shaping.Contains(name) && !CodecValue().IsMatch(name)) || without.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            // Jellyfin reads the first of a repeated value.
            var value = values.Count > 0 ? values[0] : null;
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            if (!PlainValue().IsMatch(value))
            {
                return null;
            }

            picked[name] = value;
        }

        return picked;
    }

    /// <summary>Writes values as a query string.</summary>
    /// <param name="values">The values by name.</param>
    /// <returns>The query string, with its question mark.</returns>
    public static string Write(IEnumerable<KeyValuePair<string, string>> values)
        => QueryString.Create(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Value ?? string.Empty;

    [GeneratedRegex("^[a-z0-9]{1,16}-[a-z0-9]{1,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodecValue();

    [GeneratedRegex("^[A-Za-z0-9 ,._|+:-]{1,512}$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainValue();
}
