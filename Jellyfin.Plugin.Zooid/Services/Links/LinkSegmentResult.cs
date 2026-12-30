using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using MediaBrowser.Model.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Siphonophore.Stolon;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// Sends a player one segment its source transcoded, as it arrives. The content type comes from the segment's name and never from
/// what the other server sent.
/// </summary>
public sealed class LinkSegmentResult : IActionResult
{
    private readonly HttpResponseMessage _response;
    private readonly string _name;
    private readonly TimeSpan _idleTimeout;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LinkSegmentResult"/> class.
    /// </summary>
    /// <param name="response">The source's answer, which the caller disposes.</param>
    /// <param name="name">A file name with the segment's extension.</param>
    /// <param name="idleTimeout">How long the source may send nothing.</param>
    /// <param name="logger">Writes log entries.</param>
    public LinkSegmentResult(HttpResponseMessage response, string name, TimeSpan idleTimeout, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(logger);
        _response = response;
        _name = name;
        _idleTimeout = idleTimeout;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task ExecuteResultAsync(ActionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var http = context.HttpContext;
        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = MimeTypes.GetMimeType(_name);
        http.Response.ContentLength = _response.Content.Headers.ContentLength;
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        try
        {
            var body = await _response.Content.ReadAsStreamAsync(http.RequestAborted).ConfigureAwait(false);
            await using (body.ConfigureAwait(false))
            {
                await StreamUtilities.CopyWithIdleTimeoutAsync(body, http.Response.Body, _idleTimeout, cancellationToken: http.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (http.RequestAborted.IsCancellationRequested || ex is IOException or HttpRequestException or TimeoutException)
        {
            // The answer has begun, so only closing the connection makes the player ask for the segment again.
            if (!http.RequestAborted.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "A transcoded segment stopped partway, so the player asks for it again");
                http.Abort();
            }
        }
    }
}
