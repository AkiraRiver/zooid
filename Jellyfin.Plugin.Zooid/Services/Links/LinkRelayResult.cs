using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Siphonophore.Stolon;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// Sends a player what its source made for it, such as a transcoded segment or a subtitle, as it arrives. The content type is this
/// server's own and never what the other server sent.
/// </summary>
public sealed class LinkRelayResult : IActionResult
{
    private static readonly string[] PassedHeaders = { "Content-Range", "Accept-Ranges" };

    private readonly HttpResponseMessage _response;
    private readonly string _contentType;
    private readonly TimeSpan _idleTimeout;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LinkRelayResult"/> class.
    /// </summary>
    /// <param name="response">The source's answer, which the caller disposes.</param>
    /// <param name="contentType">The content type to send it as.</param>
    /// <param name="idleTimeout">How long the source may send nothing.</param>
    /// <param name="logger">Writes log entries.</param>
    public LinkRelayResult(HttpResponseMessage response, string contentType, TimeSpan idleTimeout, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(contentType);
        ArgumentNullException.ThrowIfNull(logger);
        _response = response;
        _contentType = contentType;
        _idleTimeout = idleTimeout;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task ExecuteResultAsync(ActionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var http = context.HttpContext;
        http.Response.StatusCode = (int)_response.StatusCode;
        http.Response.ContentType = _contentType;
        http.Response.ContentLength = _response.Content.Headers.ContentLength;
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        foreach (var name in PassedHeaders)
        {
            if (_response.Headers.TryGetValues(name, out var values) || _response.Content.Headers.TryGetValues(name, out values))
            {
                http.Response.Headers[name] = string.Join(", ", values);
            }
        }

        try
        {
            var body = await _response.Content.ReadAsStreamAsync(http.RequestAborted).ConfigureAwait(false);
            await using (body.ConfigureAwait(false))
            {
                await StreamUtilities.CopyWithIdleTimeoutAsync(body, http.Response.Body, _idleTimeout, cancellationToken: http.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (http.RequestAborted.IsCancellationRequested || ex is IOException or HttpRequestException)
        {
            // The answer has begun, so only closing the connection makes the player ask again.
            if (!http.RequestAborted.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "What a source sends for a link stopped partway, so the player asks for it again");
                http.Abort();
            }
        }
    }
}
