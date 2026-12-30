using System;
using System.Threading.Tasks;
using Jellyfin.Plugin.Zooid.Models.Configuration;
using Jellyfin.Plugin.Zooid.Models.Peer;
using Jellyfin.Plugin.Zooid.Services.Links;
using Jellyfin.Plugin.Zooid.Utilities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Siphonophore.Stolon;

namespace Jellyfin.Plugin.Zooid.Api;

/// <summary>
/// The routes that transcode this server's files for a linking server, so this server reads the file, transcodes it, and sends the result.
/// </summary>
public partial class PeerController
{
    /// <summary>The longest play session a linking server may name.</summary>
    private const int MaxPlaySession = 256;

    /// <summary>
    /// Lists the segments of a transcode of one of this server's files, with the same checks as a stream of it.
    /// The rest of the query shapes the transcode, in Jellyfin's own words.
    /// </summary>
    /// <param name="itemId">The item's ID on this server.</param>
    /// <param name="viewerId">The opaque ID the linking server gives its viewer.</param>
    /// <param name="session">The play session on the linking server.</param>
    /// <param name="policy">Decides whether the connection may play the file, and whether this server transcodes for it.</param>
    /// <param name="transcodes">Runs the transcode.</param>
    /// <returns>The playlist, or 403 with the reason.</returns>
    [HttpGet("Videos/{itemId}/Playlist")]
    [RequireCompatibleProtocol]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status501NotImplemented)]
    public async Task<ActionResult<PeerTranscodePlaylist>> TranscodePlaylist(
        [FromRoute] Guid itemId,
        [FromQuery] string? viewerId,
        [FromQuery] string? session,
        [FromServices] LinkPolicy policy,
        [FromServices] LinkTranscodes transcodes)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(transcodes);
        var (peer, refusal) = TranscodeCaller(itemId, viewerId, session, policy);
        if (peer is null)
        {
            return refusal!;
        }

        var playlist = await transcodes.PlaylistAsync(HttpContext, itemId, LinkTranscodes.SessionFor(peer, viewerId!, itemId, session!), ZooidCaller.PlaysAs(HttpContext)).ConfigureAwait(false);
        return playlist is null
            ? StatusCode(StatusCodes.Status501NotImplemented, ReasonText.Of(TranslationKeys.LinkTranscodeFailed))
            : Ok(new PeerTranscodePlaylist { Playlist = playlist });
    }

    /// <summary>
    /// Transcodes and sends one segment of one of this server's files. It counts as the viewer's stream and is held to the connection's link speed.
    /// </summary>
    /// <param name="itemId">The item's ID on this server.</param>
    /// <param name="segmentId">The segment, or -1 for the header of an MP4 playlist.</param>
    /// <param name="container">The segment's container, ts or mp4.</param>
    /// <param name="viewerId">The opaque ID the linking server gives its viewer.</param>
    /// <param name="session">The play session on the linking server.</param>
    /// <param name="policy">Decides whether the connection may play the file, and whether this server transcodes for it.</param>
    /// <param name="sessions">Counts the open link streams against the limits.</param>
    /// <param name="transcodes">Runs the transcode.</param>
    /// <param name="statistics">Counts a stream that starts, for the Statistics page.</param>
    /// <returns>The segment, or 403 with the reason.</returns>
    [ZooidStream]
    [HttpGet("Videos/{itemId}/Segments/{segmentId}.{container}")]
    [RequireCompatibleProtocol]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status501NotImplemented)]
    public async Task<IActionResult> TranscodeSegment(
        [FromRoute] Guid itemId,
        [FromRoute] int segmentId,
        [FromRoute] string container,
        [FromQuery] string? viewerId,
        [FromQuery] string? session,
        [FromServices] LinkPolicy policy,
        [FromServices] LinkSessions sessions,
        [FromServices] LinkTranscodes transcodes,
        [FromServices] Services.Database.SyncStatisticsStore? statistics = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(transcodes);
        if (segmentId < -1 || container is not ("ts" or "mp4"))
        {
            return NotFound();
        }

        var (peer, refusal) = TranscodeCaller(itemId, viewerId, session, policy);
        if (peer is null)
        {
            return refusal!;
        }

        // The limits are checked again under the lock that opens the stream.
        var handle = sessions.TryOpen(peer.Key, viewerId!, itemId, peer.LinkMaxStreams, out var started);
        if (handle is null)
        {
            return StatusCode(StatusCodes.Status403Forbidden, ReasonText.Of(TranslationKeys.LinkSourceLimitReached));
        }

        HttpContext.Response.RegisterForDispose(handle);
        if (started)
        {
            CountLinkStream(statistics, peer.Key);
        }

        var speed = peer.GetLinkStreamSpeedBytes(_configManager.Configuration.IsInBandwidthSchedule());
        var written = await transcodes.SegmentAsync(
            HttpContext,
            itemId,
            segmentId,
            container,
            LinkTranscodes.SessionFor(peer, viewerId!, itemId, session!),
            ZooidCaller.PlaysAs(HttpContext),
            speed > 0 ? sessions.SpeedFor(peer.Key, viewerId, false, speed) : null).ConfigureAwait(false);
        return written ? new EmptyResult() : StatusCode(StatusCodes.Status501NotImplemented, ReasonText.Of(TranslationKeys.LinkTranscodeFailed));
    }

    /// <summary>
    /// Finds the entry of the connection that signed a transcode request, when this server transcodes the file for its viewer.
    /// </summary>
    private (SourceServer? Entry, ActionResult? Refusal) TranscodeCaller(Guid itemId, string? viewerId, string? session, LinkPolicy policy)
    {
        var (peer, refusal) = Caller();
        if (peer is null)
        {
            return (null, refusal);
        }

        string? reason = null;
        if (!policy.Transcodes(peer))
        {
            reason = ReasonText.Of(TranslationKeys.LinkTranscodingNotAllowedFor, peer.DisplayName);
        }
        else if (string.IsNullOrEmpty(session) || session.Length > MaxPlaySession)
        {
            reason = ReasonText.Of(TranslationKeys.LinkReportNoSession);
        }
        else if (policy.Check(peer, itemId, viewerId, probe: false) is { Allowed: false } verdict)
        {
            reason = verdict.Reason ?? ReasonText.Of(TranslationKeys.LinkSourceRefused);
        }

        if (reason is null)
        {
            return (peer, null);
        }

        _logger.LogWarning("Refused to transcode a link for '{Server}': {Reason}", FormatUtilities.SanitizeForLog(peer.DisplayName), FormatUtilities.SanitizeForLog(ReasonText.English(reason), 300));
        return (null, StatusCode(StatusCodes.Status403Forbidden, reason));
    }
}
