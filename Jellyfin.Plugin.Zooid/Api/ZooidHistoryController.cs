using System;
using System.Collections.Generic;
using System.Net.Mime;
using Jellyfin.Plugin.Zooid.Models.Configuration;
using Jellyfin.Plugin.Zooid.Models.History;
using Jellyfin.Plugin.Zooid.Services.History;
using Jellyfin.Plugin.Zooid.Utilities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Siphonophore.Stolon;

namespace Jellyfin.Plugin.Zooid.Api;

/// <summary>
/// The routes a connection syncs history through, for the users this server offers it and no others.
/// </summary>
[ApiController]
[AllowAnonymous]
[ZooidSigned]
[Route("Zooid/Peer/History")]
[Produces(MediaTypeNames.Application.Json)]
public class ZooidHistoryController : ControllerBase
{
    /// <summary>The largest request body read, which fits a full list of paths or states with room to spare.</summary>
    public const long MaxRequestBytes = 4 * 1024 * 1024;

    private readonly HistoryOffer _offer;
    private readonly HistoryWorker _worker;

    /// <summary>
    /// Initializes a new instance of the <see cref="ZooidHistoryController"/> class.
    /// </summary>
    /// <param name="offer">Answers about the offered users.</param>
    /// <param name="worker">Reads a connection that says something changed.</param>
    public ZooidHistoryController(HistoryOffer offer, HistoryWorker worker)
    {
        ArgumentNullException.ThrowIfNull(offer);
        ArgumentNullException.ThrowIfNull(worker);
        _offer = offer;
        _worker = worker;
    }

    /// <summary>Lists the users offered to the calling connection.</summary>
    /// <returns>The users, or 403 for a caller that is not a connection.</returns>
    [HttpGet("Users")]
    [RequireCompatibleProtocol]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public ActionResult<IReadOnlyList<HistoryUser>> Users()
        => Caller() is { } caller ? Ok(_offer.Users(caller)) : StatusCode(StatusCodes.Status403Forbidden);

    /// <summary>Reads one page of an offered user's history.</summary>
    /// <param name="query">The question.</param>
    /// <returns>The page, 400 with no body, 403 for a caller that is not a connection, or 404 when the user is not offered to it.</returns>
    [HttpPost("Items")]
    [RequireCompatibleProtocol]
    [RequestSizeLimit(MaxRequestBytes)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<HistoryPage> Items([FromBody] HistoryQuery query)
        => Caller() is not { } caller ? StatusCode(StatusCodes.Status403Forbidden)
            : query is null ? BadRequest()
            : _offer.Read(caller, query) is { } page ? Ok(page) : NotOffered();

    /// <summary>Writes states for an offered user, each only while the file still holds the state the caller read.</summary>
    /// <param name="proposals">The states.</param>
    /// <returns>One answer for each state, 400 with no body, 403 for a caller that is not a connection, or 404 when the user is not offered to it.</returns>
    [HttpPost("Apply")]
    [RequireCompatibleProtocol]
    [RequestSizeLimit(MaxRequestBytes)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<IReadOnlyList<HistoryResult>> Apply([FromBody] HistoryProposals proposals)
        => Caller() is not { } caller ? StatusCode(StatusCodes.Status403Forbidden)
            : proposals is null ? BadRequest()
            : _offer.Apply(caller, proposals) is { } results ? Ok(results) : NotOffered();

    /// <summary>Hears that the history of a user the caller offers changed, and reads it soon.</summary>
    /// <returns>204, or 403 for a caller that is not a connection.</returns>
    [HttpPost("Changed")]
    [RequireCompatibleProtocol]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public ActionResult Changed()
    {
        if (Caller() is not { } caller)
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        _worker.ReadSoon(caller.Key);
        return NoContent();
    }

    private SourceServer? Caller() => ZooidCaller.Entry(HttpContext) is { IsEnabled: true, Identity.Accepted: true } entry ? entry : null;

    private NotFoundObjectResult NotOffered() => NotFound(ReasonText.Of(TranslationKeys.HistoryUserNotOffered));
}
