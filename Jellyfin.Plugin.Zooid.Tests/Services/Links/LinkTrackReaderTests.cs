using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Jellyfin.Plugin.Zooid.Configuration;
using Jellyfin.Plugin.Zooid.Models.Configuration;
using Jellyfin.Plugin.Zooid.Services.Links;
using Jellyfin.Plugin.Zooid.Tests.Fakes;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Zooid.Tests.Services.Links;

/// <summary>
/// A subtitle or font inside a link's file comes from its source, and everything else stays with Jellyfin here.
/// </summary>
public sealed class LinkTrackReaderTests : IDisposable
{
    private static readonly Guid Viewer = Guid.Parse("22222222222222222222222222222222");
    private static readonly LinkEntry Link = new("/media/Film.strm", "/media/Film.mkv", "aaaa", "a", 1000);

    private readonly List<string> _asked = new();
    private readonly StubHandler _handler;
    private readonly LinkTrackReader _reader;
    private readonly LinkHealth _health = new();
    private bool _sends = true;
    private bool _slow;
    private HttpStatusCode _status = HttpStatusCode.OK;

    /// <summary>
    /// Initializes a new instance of the <see cref="LinkTrackReaderTests"/> class, with a source that sends tracks.
    /// </summary>
    public LinkTrackReaderTests()
    {
        _handler = new StubHandler(request =>
        {
            _asked.Add(request.RequestUri!.PathAndQuery);
            if (_slow)
            {
                throw new TaskCanceledException("the source is still reading");
            }

            var content = new ByteArrayContent(Encoding.UTF8.GetBytes("lines"));
            content.Headers.ContentType = new("text/html");
            return new HttpResponseMessage(_status) { Content = content };
        });
        var config = new PluginConfiguration();
        config.Servers.Add(new SourceServer { Key = "a", Name = "Source", Url = "http://a:8096", Identity = new ConnectionIdentity { Accepted = true, ServerId = "source" } });
        var (access, accessStub) = InterfaceStub.Create<ILinkAccess>();
        accessStub.Answer(nameof(ILinkAccess.SendsTracks), _ => _sends);
        var (media, mediaStub) = InterfaceStub.Create<IMediaSourceManager>();
        mediaStub.Answer(nameof(IMediaSourceManager.GetMediaStreams), _ => new List<MediaStream>
        {
            new() { Index = 0, IsExternal = true },
            new() { Index = 1 },
            new() { Index = 2, Type = MediaStreamType.Subtitle },
            new() { Index = 3, Type = MediaStreamType.Subtitle, IsExternal = true }
        });
        var services = new ServiceCollection().AddSingleton(media).BuildServiceProvider();
        _reader = new LinkTrackReader(new FakeConfigManager(config), new LinkStubClientFactory(_handler), access, new LinkGrants(), _health, services, NullLogger<LinkTrackReader>.Instance);
    }

    /// <inheritdoc/>
    public void Dispose() => _handler.Dispose();

    /// <summary>
    /// A subtitle inside the file is asked of the source by its place, with the part the player wants, and typed by this server.
    /// True: the film is read on the source's disk and only the lines cross the network.
    /// False: this server's ffmpeg would read the whole film for it.
    /// </summary>
    [Fact]
    public async Task AnswerAsync_SubtitleInside_ComesFromTheSource()
    {
        var context = Executing("GetSubtitle", new() { ["routeIndex"] = 2, ["routeFormat"] = "vtt", ["index"] = null, ["format"] = null, ["startPositionTicks"] = 10L, ["endPositionTicks"] = 20L, ["copyTimestamps"] = true, ["addVttTimeMap"] = true });

        var result = Assert.IsType<LinkRelayResult>(await _reader.AnswerAsync(context, Guid.NewGuid(), Link, Viewer));
        await result.ExecuteResultAsync(context);

        Assert.StartsWith("/Zooid/Peer/Videos/aaaa/Subtitles/1/Stream.vtt?startPositionTicks=10&endPositionTicks=20&copyTimestamps=true&addVttTimeMap=true&viewerId=", Assert.Single(_asked), StringComparison.Ordinal);
        Assert.DoesNotContain(Viewer.ToString("N"), _asked[0], StringComparison.OrdinalIgnoreCase);
        Assert.Equal("lines", Encoding.UTF8.GetString(((MemoryStream)context.HttpContext.Response.Body).ToArray()));
        Assert.DoesNotContain("html", context.HttpContext.Response.ContentType, StringComparison.Ordinal);
    }

    /// <summary>
    /// A font comes from the source as plain bytes.
    /// True: a source cannot have a browser read a font as a page.
    /// False: another server could run a script on this one's address.
    /// </summary>
    [Fact]
    public async Task AnswerAsync_Font_IsSentAsBytes()
    {
        var context = Executing("GetAttachment", new() { ["index"] = 5 });

        var result = Assert.IsType<LinkRelayResult>(await _reader.AnswerAsync(context, Guid.NewGuid(), Link, Viewer));
        await result.ExecuteResultAsync(context);

        Assert.StartsWith("/Zooid/Peer/Videos/aaaa/Attachments/5?", Assert.Single(_asked), StringComparison.Ordinal);
        Assert.Equal("application/octet-stream", context.HttpContext.Response.ContentType);
    }

    /// <summary>
    /// A subtitle file beside the link, a source that sends no tracks or is down, and a playlist are left to Jellyfin with nothing asked.
    /// True: what is here is read here, and an older source still works.
    /// False: a subtitle only this server has would not show.
    /// </summary>
    /// <param name="action">The action.</param>
    /// <param name="index">The track.</param>
    /// <param name="sends">Whether the source sends tracks.</param>
    /// <param name="down">Whether the source just failed.</param>
    [Theory]
    [InlineData("GetSubtitle", 3, true, false)]
    [InlineData("GetSubtitle", 2, false, false)]
    [InlineData("GetSubtitle", 2, true, true)]
    [InlineData("GetSubtitlePlaylist", 2, true, false)]
    public async Task AnswerAsync_NotTheSources_IsLeftHere(string action, int index, bool sends, bool down)
    {
        _sends = sends;
        if (down)
        {
            _health.Failed("a");
        }

        Assert.Null(await _reader.AnswerAsync(Executing(action, new() { ["routeIndex"] = index, ["routeFormat"] = "vtt" }), Guid.NewGuid(), Link, Viewer));
        Assert.Empty(_asked);
    }

    /// <summary>
    /// A source that refuses leaves the track to Jellyfin here.
    /// True: the subtitle still shows, if later.
    /// False: a source's refusal would leave the viewer with none.
    /// </summary>
    [Fact]
    public async Task AnswerAsync_SourceRefuses_IsLeftHere()
    {
        _status = HttpStatusCode.Forbidden;

        Assert.Null(await _reader.AnswerAsync(Executing("GetSubtitle", new() { ["routeIndex"] = 2, ["routeFormat"] = "vtt" }), Guid.NewGuid(), Link, Viewer));
        Assert.Single(_asked);
    }

    /// <summary>
    /// A source that takes too long over a track is not down, and the film is not read across the network in its place.
    /// True: the picture plays on and the player may ask again.
    /// False: a slow subtitle would stop the play, or start a second and slower read of the whole film.
    /// </summary>
    [Fact]
    public async Task AnswerAsync_SourceStillReading_IsAGatewayTimeoutAndNotDown()
    {
        _slow = true;

        var result = await _reader.AnswerAsync(Executing("GetSubtitle", new() { ["routeIndex"] = 2, ["routeFormat"] = "vtt" }), Guid.NewGuid(), Link, Viewer);

        Assert.Equal(StatusCodes.Status504GatewayTimeout, Assert.IsType<StatusCodeResult>(result).StatusCode);
        Assert.False(_health.IsDown("a"));
    }

    private static ActionExecutingContext Executing(string action, Dictionary<string, object?> arguments)
    {
        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();
        var context = new ActionContext(http, new RouteData(), new ControllerActionDescriptor { ActionName = action });
        return new ActionExecutingContext(context, new List<IFilterMetadata>(), arguments, new object());
    }
}
