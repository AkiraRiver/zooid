using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// Stands in front of Jellyfin's media source manager and changes one answer: a link that has its media info is not refreshed and probed
/// each time something about it is played. Every other call goes straight through. It is a proxy rather than a class of its own, so
/// a Jellyfin that adds a member to the interface does not stop the plugin from loading.
/// </summary>
public class LinkMediaSourceProxy : DispatchProxy
{
    private IMediaSourceManager _inner = null!;
    private IServiceProvider _services = null!;

    /// <summary>Puts the proxy in front of the media source manager Jellyfin registered.</summary>
    /// <param name="services">Jellyfin's services, before they are built.</param>
    /// <returns><c>true</c> when a manager was registered to stand in front of.</returns>
    public static bool Register(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var original = services.LastOrDefault(service => service.ServiceType == typeof(IMediaSourceManager) && !service.IsKeyedService);
        Func<IServiceProvider, object>? make = original?.ImplementationFactory;
        if (original?.ImplementationType is { } type)
        {
            // The provider still makes the manager itself, so it also disposes it.
            services.AddSingleton(type);
            make = provider => provider.GetRequiredService(type);
        }
        else if (original?.ImplementationInstance is { } instance)
        {
            make = _ => instance;
        }

        if (make is null)
        {
            return false;
        }

        services.Remove(original!);
        services.AddSingleton(provider => Over((IMediaSourceManager)make(provider), provider));
        return true;
    }

    /// <summary>Makes a proxy over a media source manager.</summary>
    /// <param name="inner">The manager that answers.</param>
    /// <param name="services">Resolves the plugin's services on first use, since some of them need the manager themselves.</param>
    /// <returns>The proxy.</returns>
    public static IMediaSourceManager Over(IMediaSourceManager inner, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(services);
        var proxy = Create<IMediaSourceManager, LinkMediaSourceProxy>();
        ((LinkMediaSourceProxy)(object)proxy)._inner = inner;
        ((LinkMediaSourceProxy)(object)proxy)._services = services;
        return proxy;
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (targetMethod.Name == nameof(IMediaSourceManager.GetPlaybackMediaSources)
            && args is [BaseItem item, var user, true, bool substitute, CancellationToken token]
            && item.Path?.EndsWith(LinkPaths.Extension, StringComparison.OrdinalIgnoreCase) == true)
        {
            return SourcesAsync(item, (User?)user, substitute, token);
        }

        return targetMethod.Invoke(_inner, BindingFlags.DoNotWrapExceptions, null, args, null);
    }

    private async Task<IReadOnlyList<MediaSourceInfo>> SourcesAsync(BaseItem item, User? user, bool substitute, CancellationToken cancellationToken)
    {
        var ready = false;

        // A failure here must leave Jellyfin to do what it always does.
        try
        {
            ready = _services.GetService<LinkPlayInfo>() is { } info && await info.ReadyAsync(item, _inner.GetMediaStreams).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _services.GetService<ILogger<LinkMediaSourceProxy>>()?.LogWarning(ex, "Could not tell whether a link has its media info, so Jellyfin probes it");
        }

        return await _inner.GetPlaybackMediaSources(item, user!, !ready, substitute, cancellationToken).ConfigureAwait(false);
    }
}
