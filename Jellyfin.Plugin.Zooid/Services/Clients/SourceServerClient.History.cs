using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Zooid.Models.History;
using Jellyfin.Plugin.Zooid.Utilities;
using Siphonophore.Stolon;

namespace Jellyfin.Plugin.Zooid.Services.Clients;

/// <summary>
/// Calls a connected server's history routes: the users it offers, what they have watched, and the states to write there.
/// </summary>
public partial class SourceServerClient
{
    /// <summary>The route that lists the users the server offers.</summary>
    public const string HistoryUsersPath = "/Zooid/Peer/History/Users";

    /// <summary>The route that reads an offered user's history.</summary>
    public const string HistoryItemsPath = "/Zooid/Peer/History/Items";

    /// <summary>The route that writes to an offered user's history.</summary>
    public const string HistoryApplyPath = "/Zooid/Peer/History/Apply";

    /// <summary>The route that hears that an offered user's history changed.</summary>
    public const string HistoryChangedPath = "/Zooid/Peer/History/Changed";

    /// <summary>
    /// Lists the users the connected server offers this one.
    /// </summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The users.</returns>
    /// <exception cref="HttpRequestException">The server refused or failed.</exception>
    public virtual async Task<List<HistoryUser>> GetHistoryUsersAsync(CancellationToken cancellationToken = default)
        => await HistoryAsync<List<HistoryUser>>(HttpMethod.Get, HistoryUsersPath, null, cancellationToken).ConfigureAwait(false) ?? new List<HistoryUser>();

    /// <summary>
    /// Reads one page of an offered user's history.
    /// </summary>
    /// <param name="query">The question.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The page, or null when the server does not offer the user.</returns>
    /// <exception cref="HttpRequestException">The server refused or failed.</exception>
    public virtual Task<HistoryPage?> ReadHistoryAsync(HistoryQuery query, CancellationToken cancellationToken = default)
        => HistoryAsync<HistoryPage>(HttpMethod.Post, HistoryItemsPath, query, cancellationToken);

    /// <summary>
    /// Asks the connected server to write states for an offered user.
    /// </summary>
    /// <param name="proposals">The states.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>One answer for each state, or null when the server does not offer the user.</returns>
    /// <exception cref="HttpRequestException">The server refused or failed.</exception>
    public virtual Task<List<HistoryResult>?> ApplyHistoryAsync(HistoryProposals proposals, CancellationToken cancellationToken = default)
        => HistoryAsync<List<HistoryResult>>(HttpMethod.Post, HistoryApplyPath, proposals, cancellationToken);

    /// <summary>
    /// Tells the connected server that the history of a user offered to it changed, without saying whose.
    /// </summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>A task that completes once it answered.</returns>
    /// <exception cref="HttpRequestException">The server refused or failed.</exception>
    public virtual Task SendHistoryChangedAsync(CancellationToken cancellationToken = default)
        => HistoryAsync<object>(HttpMethod.Post, HistoryChangedPath, null, cancellationToken);

    // Only the route's own 404 means the user is not offered. Any other refusal is a failure to try again.
    private async Task<T?> HistoryAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
        where T : class
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (status, parsed, text) = await PeerRequestAsync<T>(method, path, body, cancellationToken).ConfigureAwait(false);
        if (status == 404 && ReasonText.Is(ReasonText.FromBody(text), TranslationKeys.HistoryUserNotOffered))
        {
            return null;
        }

        return status is >= 200 and < 300
            ? parsed
            : throw new ReasonHttpException(TranslationKeys.PeerAnsweredTo, (System.Net.HttpStatusCode)status, status, "history", ReasonText.FromBody(text));
    }
}
