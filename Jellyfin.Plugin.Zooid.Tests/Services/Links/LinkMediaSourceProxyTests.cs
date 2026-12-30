using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Zooid.Services.Links;
using Jellyfin.Plugin.Zooid.Tests.Fakes;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Zooid.Tests.Services.Links;

/// <summary>
/// Jellyfin is told not to probe a link that has its media info, and every other call to its media source manager is its own.
/// </summary>
public sealed class LinkMediaSourceProxyTests
{
    private readonly IMediaSourceManager _inner;
    private readonly InterfaceStub _calls;
    private readonly LinkFakeRegistry _links = new LinkFakeRegistry().Add(new LinkEntry("/m/Film.strm", "/m/Film.mkv", "aaaa", "a", 1));

    /// <summary>
    /// Initializes a new instance of the <see cref="LinkMediaSourceProxyTests"/> class, with a manager that has a video track for every item.
    /// </summary>
    public LinkMediaSourceProxyTests()
    {
        (_inner, _calls) = InterfaceStub.Create<IMediaSourceManager>();
        _calls.Answer(nameof(IMediaSourceManager.GetMediaStreams), _ => new List<MediaStream> { new() { Type = MediaStreamType.Video } });
        _calls.Answer(nameof(IMediaSourceManager.GetPlaybackMediaSources), _ => Task.FromResult<IReadOnlyList<MediaSourceInfo>>(new List<MediaSourceInfo>()));
    }

    /// <summary>
    /// A link with its media info plays with no probe. A user's own .strm, a link with none, and a plain file keep Jellyfin's own rule.
    /// True: pressing play on a link answers from what is saved, and anything else is as Jellyfin has it.
    /// False: every play, subtitle, and font of a link would read the film across the network first, or a user's stream would never be probed.
    /// </summary>
    /// <param name="path">The item's path.</param>
    /// <param name="hasInfo">Whether the item has its media info.</param>
    /// <param name="asked">Whether the caller allows a probe.</param>
    /// <param name="probes">Whether Jellyfin may probe.</param>
    [Theory]
    [InlineData("/m/Film.strm", true, true, false)]
    [InlineData("/m/Film.strm", false, true, true)]
    [InlineData("/m/Film.strm", true, false, false)]
    [InlineData("/m/Own.strm", true, true, true)]
    [InlineData("/m/Plain.mkv", true, true, true)]
    public async Task GetPlaybackMediaSources_ProbesOnlyWhatHasNothingSaved(string path, bool hasInfo, bool asked, bool probes)
    {
        var item = new Movie { Id = Guid.NewGuid(), Path = path, RunTimeTicks = hasInfo ? 1 : null };

        await Proxy().GetPlaybackMediaSources(item, null!, asked, true, CancellationToken.None);

        var call = Assert.Single(_calls.Calls, c => c.Name == nameof(IMediaSourceManager.GetPlaybackMediaSources));
        Assert.Equal(new object?[] { item, null, probes, true }, call.Args[..4]);
    }

    /// <summary>
    /// Every other member goes to Jellyfin's manager, and its exceptions come back as they were thrown.
    /// True: Jellyfin behaves as it does without the plugin.
    /// False: a caller that catches one exception would see another.
    /// </summary>
    [Fact]
    public void OtherMembers_GoStraightThrough()
    {
        _calls.Answer(nameof(IMediaSourceManager.GetPathProtocol), _ => throw new InvalidOperationException("own"));
        var proxy = Proxy();

        Assert.Single(proxy.GetMediaStreams(Guid.NewGuid()));
        Assert.Equal("own", Assert.Throws<InvalidOperationException>(() => proxy.GetPathProtocol("x")).Message);
    }

    /// <summary>
    /// The proxy takes the place of the manager Jellyfin registered, once, and does nothing where none was.
    /// True: every part of Jellyfin that plays a link goes through it.
    /// False: Jellyfin would run two managers, or fail to start.
    /// </summary>
    [Fact]
    public void Register_StandsInFrontOfTheRegisteredManager()
    {
        var services = new ServiceCollection();
        var none = LinkMediaSourceProxy.Register(services);
        services.AddSingleton(_inner);

        var registered = LinkMediaSourceProxy.Register(services);
        using var provider = services.BuildServiceProvider();
        var manager = Assert.Single(provider.GetServices<IMediaSourceManager>());

        Assert.Equal((false, true), (none, registered));
        Assert.IsAssignableFrom<LinkMediaSourceProxy>(manager);
        Assert.Same(manager, provider.GetRequiredService<IMediaSourceManager>());
        Assert.Single(manager.GetMediaStreams(Guid.NewGuid()));
    }

    private IMediaSourceManager Proxy()
    {
        var library = InterfaceStub.Create<ILibraryManager>().Proxy;
        var none = new ServiceCollection().BuildServiceProvider();
        var info = new LinkMediaInfo(none, library, new FakeConfigManager(), new FakeClientFactory(), NullLogger<LinkMediaInfo>.Instance);
        var probe = new LinkProbe(library, InterfaceStub.Create<IProviderManager>().Proxy, InterfaceStub.Create<IFileSystem>().Proxy, _links, new LinkGrants(), NullLogger<LinkProbe>.Instance, info);
        var services = new ServiceCollection().AddSingleton(new LinkPlayInfo(_links, info, probe, NullLogger<LinkPlayInfo>.Instance)).BuildServiceProvider();
        return LinkMediaSourceProxy.Over(_inner, services);
    }
}
