using System;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Zooid.Tests.Fakes;

/// <summary>
/// Stands in for Jellyfin's HLS controller, by its name, its action names, and the shape of its answers. It answers with what it was
/// asked, so a test can read what reached Jellyfin.
/// </summary>
[ApiController]
[Authorize]
[Route("")]
public sealed class DynamicHlsController : ControllerBase
{
    /// <summary>Lists two segments, each with this request's own query, as Jellyfin does.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="mediaSourceId">The version.</param>
    /// <param name="videoCodec">The codec, checked as Jellyfin checks it.</param>
    /// <returns>The playlist.</returns>
    [HttpGet("Videos/{itemId}/main.m3u8")]
    public ActionResult GetVariantHlsVideoPlaylist([FromRoute, Required] Guid itemId, [FromQuery] string? mediaSourceId, [FromQuery][RegularExpression("^[a-z0-9,]{0,40}$")] string? videoCodec)
    {
        var text = new StringBuilder("#EXTM3U\n");
        for (var i = 0; i < 2; i++)
        {
            text.Append("#EXTINF:6.000000, nodesc\nhls1/main/").Append(i).Append(".ts").Append(Request.QueryString).Append("&runtimeTicks=").Append(i * 60000000).Append("&actualSegmentLengthTicks=60000000\n");
        }

        return itemId.ToString("N") == mediaSourceId && videoCodec is not null
            ? new FileContentResult(Encoding.UTF8.GetBytes(text.ToString()), "application/vnd.apple.mpegurl")
            : NotFound();
    }

    /// <summary>Sends a file that says who asked for which segment, and how.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="playlistId">The playlist.</param>
    /// <param name="segmentId">The segment.</param>
    /// <param name="container">Its container.</param>
    /// <param name="runtimeTicks">Its start.</param>
    /// <returns>The file.</returns>
    [HttpGet("Videos/{itemId}/hls1/{playlistId}/{segmentId}.{container}")]
    public ActionResult GetHlsVideoSegment([FromRoute, Required] Guid itemId, [FromRoute, Required] string playlistId, [FromRoute, Required] int segmentId, [FromRoute, Required] string container, [FromQuery, Required] long runtimeTicks)
    {
        var path = Path.Combine(Path.GetTempPath(), "zooid-segment-" + Guid.NewGuid().ToString("N"));
        System.IO.File.WriteAllText(path, $"{itemId:N}|{playlistId}|{segmentId}|{container}|{runtimeTicks}|{User.FindFirst("Jellyfin-UserId")?.Value}|{Request.Path}{Request.QueryString}");
        Response.OnCompleted(() =>
        {
            System.IO.File.Delete(path);
            return System.Threading.Tasks.Task.CompletedTask;
        });
        return PhysicalFile(path, "video/mp2t");
    }
}
