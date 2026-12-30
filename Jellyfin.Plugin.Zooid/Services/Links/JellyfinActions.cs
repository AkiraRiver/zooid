using System;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// Runs one of Jellyfin's own actions as the answer to a signed request, as a local user and with no Jellyfin token. The caller decides
/// first whether the connection may have what the action answers.
/// </summary>
[PluginService(ServiceLifetime.Singleton)]
public sealed class JellyfinActions
{
    private const string UserIdClaim = "Jellyfin-UserId";

    private readonly IActionDescriptorCollectionProvider _actions;
    private readonly IActionInvokerFactory _invokers;

    /// <summary>
    /// Initializes a new instance of the <see cref="JellyfinActions"/> class.
    /// </summary>
    /// <param name="actions">Finds Jellyfin's actions.</param>
    /// <param name="invokers">Runs them.</param>
    public JellyfinActions(IActionDescriptorCollectionProvider actions, IActionInvokerFactory invokers)
    {
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(invokers);
        _actions = actions;
        _invokers = invokers;
    }

    /// <summary>Runs an action, which writes the answer, and puts the request back as it was.</summary>
    /// <param name="context">The signed request.</param>
    /// <param name="controller">The controller's name.</param>
    /// <param name="action">The action's name.</param>
    /// <param name="values">The action's route values.</param>
    /// <param name="path">The path the action reads as its own.</param>
    /// <param name="query">The query the action reads, with its question mark, or empty.</param>
    /// <param name="playsAs">The local user to run as, or null for none.</param>
    /// <returns><c>true</c> once it has run, or <c>false</c> when this Jellyfin has no such action.</returns>
    public async Task<bool> RunAsync(HttpContext context, string controller, string action, RouteValueDictionary values, string path, string query, Guid? playsAs)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(values);
        var descriptor = _actions.ActionDescriptors.Items
            .OfType<ControllerActionDescriptor>()
            .FirstOrDefault(a => string.Equals(a.ControllerName, controller, StringComparison.Ordinal) && string.Equals(a.ActionName, action, StringComparison.Ordinal));
        if (descriptor is null)
        {
            return false;
        }

        values["controller"] = controller;
        values["action"] = action;
        var request = context.Request;
        var (oldPath, oldQuery, oldUser) = (request.Path, request.QueryString, context.User);
        try
        {
            request.Path = path;
            request.QueryString = new QueryString(query);
            context.User = new ClaimsPrincipal(playsAs is { } userId
                ? new ClaimsIdentity(new[] { new Claim(UserIdClaim, userId.ToString("N", CultureInfo.InvariantCulture)) }, LinkPolicy.ClientName)
                : new ClaimsIdentity());
            if (_invokers.CreateInvoker(new ActionContext(context, new RouteData(values), descriptor)) is not { } invoker)
            {
                return false;
            }

            await invoker.InvokeAsync().ConfigureAwait(false);
            return true;
        }
        finally
        {
            (request.Path, request.QueryString, context.User) = (oldPath, oldQuery, oldUser);
        }
    }
}
