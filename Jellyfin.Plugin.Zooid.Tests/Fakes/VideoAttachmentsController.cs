using System;
using System.Text;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Zooid.Tests.Fakes;

/// <summary>
/// Stands in for Jellyfin's attachment controller, by its name, its action, and its parameters. It answers with what it was asked.
/// </summary>
[ApiController]
[Route("Videos")]
public sealed class VideoAttachmentsController : ControllerBase
{
    /// <summary>Sends text that says which attachment was asked for.</summary>
    /// <param name="videoId">The item.</param>
    /// <param name="mediaSourceId">The version.</param>
    /// <param name="index">The attachment's index.</param>
    /// <returns>The text.</returns>
    [HttpGet("{videoId}/{mediaSourceId}/Attachments/{index}")]
    public ActionResult GetAttachment([FromRoute] Guid videoId, [FromRoute] string mediaSourceId, [FromRoute] int index)
        => File(Encoding.UTF8.GetBytes($"{videoId:N}|{mediaSourceId}|{index}"), "font/ttf");
}
