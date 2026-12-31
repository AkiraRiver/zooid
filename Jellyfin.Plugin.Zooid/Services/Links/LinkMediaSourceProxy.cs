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
        var played = args is [BaseItem first, ..] ? first : null;
        var isStrm = played?.Path?.EndsWith(LinkPaths.Extension, StringComparison.OrdinalIgnoreCase) == true;
        switch (targetMethod.Name)
        {
            case nameof(IMediaSourceManager.GetPlaybackMediaSources) when args is [BaseItem item, var user, bool probe, bool substitute, CancellationToken token]:
                return SourcesAsync(item, (User?)user, probe, isStrm, substitute, token);

            // Lists ask for this per item, so the file is read only where the item has lost its address.
            case nameof(IMediaSourceManager.GetStaticMediaSources):
                if (isStrm && string.IsNullOrEmpty(played!.ShortcutPath))
                {
                    Try(info => info.KeepAddress(played));
                }

                return Addressed((IReadOnlyList<MediaSourceInfo>?)Call(targetMethod, args));
            case nameof(IMediaSourceManager.GetMediaSource) when Call(targetMethod, args) is Task<MediaSourceInfo> source:
                return AddressedAsync(source);
            default:
                return Call(targetMethod, args);
        }
    }

    private object? Call(MethodInfo method, object?[]? args)
        => method.Invoke(_inner, BindingFlags.DoNotWrapExceptions, null, args, null);

    /// <summary>Does something for a link. A failure is only logged, since it must leave Jellyfin to do what it always does.</summary>
    private void Try(Action<LinkPlayInfo> action)
    {
        try
        {
            if (_services.GetService<LinkPlayInfo>() is { } info)
            {
                action(info);
            }
        }
        catch (Exception ex)
        {
            _services.GetService<ILogger<LinkMediaSourceProxy>>()?.LogWarning(ex, "Could not give a link its address, so Jellyfin has what it saved");
        }
    }

    private IReadOnlyList<MediaSourceInfo>? Addressed(IReadOnlyList<MediaSourceInfo>? sources)
    {
        for (var i = 0; i < (sources?.Count ?? 0); i++)
        {
            var source = sources![i];
            if (source.Path?.EndsWith(LinkPaths.Extension, StringComparison.OrdinalIgnoreCase) == true)
            {
                Try(info => info.KeepAddress(source));
            }
        }

        return sources;
    }

    private async Task<MediaSourceInfo> AddressedAsync(Task<MediaSourceInfo> asked)
    {
        var source = await asked.ConfigureAwait(false);
        if (source is not null)
        {
            Addressed([source]);
        }

        return source!;
    }

    private async Task<IReadOnlyList<MediaSourceInfo>> SourcesAsync(BaseItem item, User? user, bool probe, bool isStrm, bool substitute, CancellationToken cancellationToken)
    {
        if (isStrm)
        {
            Try(info => info.KeepAddress(item));
            probe = probe && !await ReadyAsync(item).ConfigureAwait(false);
        }

        return Addressed(await _inner.GetPlaybackMediaSources(item, user!, probe, substitute, cancellationToken).ConfigureAwait(false))!;
    }

    private async Task<bool> ReadyAsync(BaseItem item)
    {

        // A failure here must leave Jellyfin to do what it always does.
        try
        {
            return _services.GetService<LinkPlayInfo>() is { } info && await info.ReadyAsync(item, _inner.GetMediaStreams).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _services.GetService<ILogger<LinkMediaSourceProxy>>()?.LogWarning(ex, "Could not tell whether a link has its media info, so Jellyfin probes it");
            return false;
        }
    }
}
