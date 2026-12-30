using System;
using System.Text;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Zooid.Tests.Fakes;

/// <summary>
/// Stands in for Jellyfin's subtitle controller, by its name, its action, and its parameters. It answers with what it was asked.
/// </summary>
[ApiController]
[Route("")]
public sealed class SubtitleController : ControllerBase
{
    /// <summary>Sends text that says which subtitle was asked for, and how.</summary>
    /// <param name="routeItemId">The item.</param>
    /// <param name="routeMediaSourceId">The version.</param>
    /// <param name="routeIndex">The subtitle's index.</param>
    /// <param name="routeFormat">The format.</param>
    /// <param name="endPositionTicks">Where the part ends.</param>
    /// <param name="copyTimestamps">Whether the times are kept.</param>
    /// <param name="addVttTimeMap">Whether a time map is added.</param>
    /// <param name="startPositionTicks">Where the part starts.</param>
    /// <returns>The text.</returns>
    [HttpGet("Videos/{routeItemId}/{routeMediaSourceId}/Subtitles/{routeIndex}/Stream.{routeFormat}")]
    public ActionResult GetSubtitle([FromRoute] Guid routeItemId, [FromRoute] string routeMediaSourceId, [FromRoute] int routeIndex, [FromRoute] string routeFormat, [FromQuery] long? endPositionTicks, [FromQuery] bool copyTimestamps, [FromQuery] bool addVttTimeMap, [FromQuery] long startPositionTicks)
        => File(Encoding.UTF8.GetBytes($"{routeItemId:N}|{routeMediaSourceId}|{routeIndex}|{routeFormat}|{startPositionTicks}|{endPositionTicks}|{copyTimestamps}|{addVttTimeMap}"), "text/vtt");
}
