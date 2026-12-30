using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.Zooid.Services.Links;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Zooid.Tests.Fakes;

/// <summary>
/// The parts of a Jellyfin server that run its HLS actions: ASP.NET Core's real MVC over <see cref="DynamicHlsController"/>, <see cref="SubtitleController"/>, and <see cref="VideoAttachmentsController"/>, and a recorded transcode manager.
/// </summary>
public sealed class HlsHost : IDisposable
{
    private readonly ServiceProvider _provider;

    /// <summary>
    /// Initializes a new instance of the <see cref="HlsHost"/> class.
    /// </summary>
    /// <param name="withHls">Whether the server has the HLS controller.</param>
    public HlsHost(bool withHls = true)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new DiagnosticListener("hls"));
        services.AddSingleton(InterfaceStub.Create<IWebHostEnvironment>().Proxy);
        services.AddControllers().ConfigureApplicationPartManager(parts =>
        {
            parts.ApplicationParts.Clear();
            if (withHls)
            {
                parts.ApplicationParts.Add(new OneController());
            }
        });
        _provider = services.BuildServiceProvider();
        (var manager, Manager) = InterfaceStub.Create<ITranscodeManager>();
        var (media, mediaStub) = InterfaceStub.Create<IMediaSourceManager>();
        mediaStub.Answer(nameof(IMediaSourceManager.GetMediaStreams), _ => Streams);
        var actions = new JellyfinActions(_provider.GetRequiredService<IActionDescriptorCollectionProvider>(), _provider.GetRequiredService<IActionInvokerFactory>());
        Transcodes = new LinkTranscodes(actions, media, manager);
        Tracks = new LinkTrackFiles(actions, media);
    }

    /// <summary>Gets the recorder behind the transcode manager.</summary>
    public InterfaceStub Manager { get; }

    /// <summary>Gets the transcodes over this server.</summary>
    public LinkTranscodes Transcodes { get; }

    /// <summary>Gets the subtitles and fonts over this server.</summary>
    public LinkTrackFiles Tracks { get; }

    /// <summary>Gets the tracks every item here has, with an audio file beside the film numbered first.</summary>
    public List<MediaStream> Streams { get; } = new()
    {
        new() { Index = 0, Type = MediaStreamType.Audio, IsExternal = true },
        new() { Index = 1, Type = MediaStreamType.Video },
        new() { Index = 2, Type = MediaStreamType.Audio },
        new() { Index = 3, Type = MediaStreamType.Subtitle }
    };

    /// <summary>Builds a request as it reaches a signed route.</summary>
    /// <param name="query">The query the linking server sent.</param>
    /// <returns>The request, whose answer is kept in memory.</returns>
    public DefaultHttpContext Request(string query)
    {
        var context = new DefaultHttpContext { RequestServices = _provider };
        context.Request.Method = "GET";
        context.Request.Path = "/Zooid/Peer/Videos/x";
        context.Request.QueryString = new QueryString(query);
        context.Response.Body = new MemoryStream();
        return context;
    }

    /// <inheritdoc/>
    public void Dispose() => _provider.Dispose();

    /// <summary>An application with the stand-ins for Jellyfin's controllers and nothing else.</summary>
    private sealed class OneController : ApplicationPart, IApplicationPartTypeProvider
    {
        public override string Name => "Hls";

        public System.Collections.Generic.IEnumerable<TypeInfo> Types => new[] { typeof(DynamicHlsController).GetTypeInfo(), typeof(SubtitleController).GetTypeInfo(), typeof(VideoAttachmentsController).GetTypeInfo() };
    }
}
