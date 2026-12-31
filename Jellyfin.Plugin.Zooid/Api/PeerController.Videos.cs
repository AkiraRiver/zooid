using System;
using System.Threading.Tasks;
using Jellyfin.Plugin.Zooid.Models.Configuration;
using Jellyfin.Plugin.Zooid.Models.Peer;
using Jellyfin.Plugin.Zooid.Services.Links;
using Jellyfin.Plugin.Zooid.Services.Peer;
using Jellyfin.Plugin.Zooid.Utilities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Siphonophore.Stolon;

namespace Jellyfin.Plugin.Zooid.Api;

/// <summary>
/// The routes that work on this server's files for a linking server. This server reads the file, transcodes it or takes a track out of
/// it, and sends the result. The speed test measures the way there.
/// </summary>
public partial class PeerController
{
    /// <summary>The longest play session a linking server may name.</summary>
    private const int MaxPlaySession = 256;

    /// <summary>How many seconds of the link speed a speed test may be sent at once.</summary>
    private const double SpeedTestBurstSeconds = 0.25;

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

        var play = LinkTranscodes.NameOf(session);
        _logger.LogInformation(
            "Zooid transcode {Play}: '{Server}' asks this server to transcode item {ItemId} to {Video} and {Audio}",
            play,
            FormatUtilities.SanitizeForLog(peer.DisplayName),
            itemId,
            FormatUtilities.SanitizeForLog(Request.Query["VideoCodec"].ToString(), 40),
            FormatUtilities.SanitizeForLog(Request.Query["AudioCodec"].ToString(), 40));
        var playlist = await transcodes.PlaylistAsync(HttpContext, itemId, LinkTranscodes.SessionFor(peer, viewerId!, itemId, session!), ZooidCaller.PlaysAs(HttpContext)).ConfigureAwait(false);
        if (playlist is null)
        {
            _logger.LogWarning("Zooid transcode {Play}: Jellyfin gave no playlist for item {ItemId}", play, itemId);
        }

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
    /// Sends a subtitle inside one of this server's files, with the same checks as a stream of it. It counts as no stream.
    /// </summary>
    /// <param name="itemId">The item's ID on this server.</param>
    /// <param name="place">The subtitle's place among the tracks inside the file, from 0.</param>
    /// <param name="format">The format to send it in, such as vtt.</param>
    /// <param name="viewerId">The opaque ID the linking server gives its viewer.</param>
    /// <param name="startPositionTicks">Where the part to send starts.</param>
    /// <param name="endPositionTicks">Where the part to send ends, or null for the end.</param>
    /// <param name="copyTimestamps">Whether the times stay the film's own.</param>
    /// <param name="addVttTimeMap">Whether a WebVTT part says where it sits in an HLS stream.</param>
    /// <param name="policy">Decides whether the connection may play the file.</param>
    /// <param name="tracks">Sends the subtitle.</param>
    /// <returns>The subtitle, or 403 with the reason.</returns>
    [ZooidStream]
    [HttpGet("Videos/{itemId}/Subtitles/{place}/Stream.{format}")]
    [RequireCompatibleProtocol]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> TrackSubtitle(
        [FromRoute] Guid itemId,
        [FromRoute] int place,
        [FromRoute] string format,
        [FromQuery] string? viewerId,
        [FromQuery] long startPositionTicks,
        [FromQuery] long? endPositionTicks,
        [FromQuery] bool copyTimestamps,
        [FromQuery] bool addVttTimeMap,
        [FromServices] LinkPolicy policy,
        [FromServices] LinkTrackFiles tracks)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(tracks);
        if (TrackRefusal(itemId, viewerId, policy) is { } refusal)
        {
            return refusal;
        }

        var part = new SubtitlePart(startPositionTicks, endPositionTicks, copyTimestamps, addVttTimeMap);
        return place >= 0 && LinkTrackFiles.IsFormat(format) && await tracks.SubtitleAsync(HttpContext, itemId, place, format, part, ZooidCaller.PlaysAs(HttpContext)).ConfigureAwait(false)
            ? new EmptyResult()
            : NotFound();
    }

    /// <summary>
    /// Sends a file attached inside one of this server's files, such as a subtitle's font, with the same checks as a stream of it.
    /// </summary>
    /// <param name="itemId">The item's ID on this server.</param>
    /// <param name="index">The attachment's index.</param>
    /// <param name="viewerId">The opaque ID the linking server gives its viewer.</param>
    /// <param name="policy">Decides whether the connection may play the file.</param>
    /// <param name="tracks">Sends the attachment.</param>
    /// <returns>The attachment, or 403 with the reason.</returns>
    [ZooidStream]
    [HttpGet("Videos/{itemId}/Attachments/{index}")]
    [RequireCompatibleProtocol]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> TrackAttachment([FromRoute] Guid itemId, [FromRoute] int index, [FromQuery] string? viewerId, [FromServices] LinkPolicy policy, [FromServices] LinkTrackFiles tracks)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(tracks);
        if (TrackRefusal(itemId, viewerId, policy) is { } refusal)
        {
            return refusal;
        }

        return await tracks.AttachmentAsync(HttpContext, itemId, index, ZooidCaller.PlaysAs(HttpContext)).ConfigureAwait(false) ? new EmptyResult() : NotFound();
    }

    /// <summary>
    /// Sends bytes that let another server measure its connection to this one. They are held to the connection's link speed, as a link is.
    /// </summary>
    /// <param name="bytes">How many bytes to send, up to <see cref="PeerSpeedSource.MaxBytes"/>.</param>
    /// <param name="source">Sends the bytes.</param>
    /// <returns>The bytes, or 429 while the connection already runs a test.</returns>
    [ZooidStream]
    [HttpGet("Videos/Speed")]
    [RequireCompatibleProtocol]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Speed([FromQuery] int bytes, [FromServices] PeerSpeedSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var (peer, refusal) = Caller();
        if (peer is null)
        {
            return refusal!;
        }

        if (bytes is < 1 or > PeerSpeedSource.MaxBytes)
        {
            return StatusCode(StatusCodes.Status400BadRequest);
        }

        // A burst as long as a player's would read as a faster connection than it keeps, and one this short keeps the bytes even.
        var speed = peer.GetLinkStreamSpeedBytes(_configManager.Configuration.IsInBandwidthSchedule());
        return await source.WriteAsync(HttpContext, peer.Key, bytes, speed > 0 ? new SpeedBucket(speed, SpeedTestBurstSeconds) : null).ConfigureAwait(false)
            ? new EmptyResult()
            : StatusCode(StatusCodes.Status429TooManyRequests);
    }

    /// <summary>Why the calling connection may not have a track of a file, or null when it may.</summary>
    private ActionResult? TrackRefusal(Guid itemId, string? viewerId, LinkPolicy policy)
    {
        var (peer, refusal) = Caller();
        if (peer is null)
        {
            return refusal;
        }

        var verdict = policy.Check(peer, itemId, viewerId, probe: false, watching: false);
        return verdict.Allowed ? null : StatusCode(StatusCodes.Status403Forbidden, verdict.Reason);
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

        _logger.LogWarning("Zooid transcode {Play}: refused for '{Server}': {Reason}", LinkTranscodes.NameOf(session), FormatUtilities.SanitizeForLog(peer.DisplayName), FormatUtilities.SanitizeForLog(ReasonText.English(reason), 300));
        return (null, StatusCode(StatusCodes.Status403Forbidden, reason));
    }
}
