using System.Collections.Generic;
using System.Globalization;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>Which part of a subtitle a player asks for, and how it is timed.</summary>
/// <param name="StartPositionTicks">Where the part starts.</param>
/// <param name="EndPositionTicks">Where the part ends, or null for the subtitle's end.</param>
/// <param name="CopyTimestamps">Whether the times stay the film's own.</param>
/// <param name="AddVttTimeMap">Whether a WebVTT part says where it sits in an HLS stream.</param>
public sealed record SubtitlePart(long StartPositionTicks, long? EndPositionTicks, bool CopyTimestamps, bool AddVttTimeMap)
{
    /// <summary>The part as query values, with the names Jellyfin's subtitle route uses.</summary>
    /// <returns>The values.</returns>
    public IEnumerable<KeyValuePair<string, string>> Values()
    {
        yield return new("startPositionTicks", StartPositionTicks.ToString(CultureInfo.InvariantCulture));
        if (EndPositionTicks is { } end)
        {
            yield return new("endPositionTicks", end.ToString(CultureInfo.InvariantCulture));
        }

        yield return new("copyTimestamps", CopyTimestamps ? "true" : "false");
        yield return new("addVttTimeMap", AddVttTimeMap ? "true" : "false");
    }
}
