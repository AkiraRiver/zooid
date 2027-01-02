using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Data;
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
/// A player's HLS request for a link is answered from its source's transcode when the source runs one, and left to this server otherwise.
/// </summary>
public sealed class LinkTranscoderTests : IDisposable
{
    private const string Playlist = "{\"Playlist\":\"#EXTM3U\\nhls1/main/0.ts?runtimeTicks=0&actualSegmentLengthTicks=60000000\\n\"}";
    private const string Player = "?DeviceId=tv&MediaSourceId=here&ApiKey=token&PlaySessionId=play&VideoCodec=h264&AudioStreamIndex=1";
    private static readonly Guid Version = Guid.Parse("33333333333333333333333333333333");
    private static readonly LinkEntry Link = new("/media/Film.strm", "/media/Film.mkv", "aaaa", "a", 1000);

    private readonly User _user = new("viewer", "Default", "Default");
    private readonly LinkGrants _grants = new();
    private readonly LinkHealth _health = new();
    private readonly List<string> _asked = new();
    private readonly StubHandler _handler;
    private readonly LinkTranscoder _transcoder;
    private bool _offered = true;
    private Func<string, HttpResponseMessage> _source;

    /// <summary>
    /// Initializes a new instance of the <see cref="LinkTranscoderTests"/> class, with a source that transcodes and a user who may.
    /// </summary>
    public LinkTranscoderTests()
    {
        _user.SetPermission(PermissionKind.EnableVideoPlaybackTranscoding, true);
        _source = path => path.Contains("/Playlist?", StringComparison.Ordinal) ? ControllerTestHarness.Json(Playlist) : Bytes("segment");
        _handler = new StubHandler(request =>
        {
            _asked.Add(request.RequestUri!.PathAndQuery);
            return _source(request.RequestUri.PathAndQuery);
        });

        var config = new PluginConfiguration();
        config.Servers.Add(new SourceServer { Key = "a", Name = "Source", Url = "http://a:8096", Identity = new ConnectionIdentity { Accepted = true, ServerId = "source" } });
        var (access, accessStub) = InterfaceStub.Create<ILinkAccess>();
        accessStub.Answer(nameof(ILinkAccess.AllowsTranscoding), args => _offered && (string?)args[0] == "a");
        var (users, usersStub) = InterfaceStub.Create<IUserManager>();
        usersStub.Answer(nameof(IUserManager.GetUserById), _ => _user);
        var (media, mediaStub) = InterfaceStub.Create<IMediaSourceManager>();
        mediaStub.Answer(nameof(IMediaSourceManager.GetMediaStreams), _ => new List<MediaStream>
        {
            new() { Index = 0, Type = MediaStreamType.Video },
            new() { Index = 1, Type = MediaStreamType.Audio },
            new() { Index = 2, Type = MediaStreamType.Subtitle },
            new() { Index = 3, Type = MediaStreamType.Subtitle, IsExternal = true }
        });
        var services = new ServiceCollection().AddSingleton(users).AddSingleton(media).BuildServiceProvider();
        _transcoder = new LinkTranscoder(new FakeConfigManager(config), new LinkStubClientFactory(_handler), access, _grants, _health, services, NullLogger<LinkTranscoder>.Instance);
        _grants.Grant(Link.LinkId, _user.Id, new LinkRoute("a", "aaaa"));
    }

    /// <inheritdoc/>
    public void Dispose() => _handler.Dispose();

    /// <summary>
    /// The playlist and its segments come from the source, and the player's token and device stay here.
    /// True: the source reads and transcodes the file, and this server only passes the segments on.
    /// False: this server's ffmpeg would transcode the link, or its user's token would reach another server.
    /// </summary>
    [Fact]
    public async Task AnswerAsync_SourceTranscodes_AnswersFromIt()
    {
        var playlist = Assert.IsType<ContentResult>(await Ask(LinkTranscodes.PlaylistAction, Player));
        var context = Executing(LinkTranscodes.SegmentAction, Player + "&runtimeTicks=0&actualSegmentLengthTicks=60000000");
        var segment = Assert.IsType<LinkRelayResult>(await _transcoder.AnswerAsync(context, Version, Link, _user.Id));
        await segment.ExecuteResultAsync(context);

        Assert.Contains("hls1/main/0.ts" + Player + "&runtimeTicks=0&actualSegmentLengthTicks=60000000\n", playlist.Content, StringComparison.Ordinal);
        Assert.Equal("segment", Encoding.UTF8.GetString(((MemoryStream)context.HttpContext.Response.Body).ToArray()));
        Assert.Equal((MediaBrowser.Model.Net.MimeTypes.GetMimeType("0.ts"), (long?)7), (context.HttpContext.Response.ContentType, context.HttpContext.Response.ContentLength));
        Assert.Equal(2, _asked.Count);
        Assert.StartsWith("/Zooid/Peer/Videos/aaaa/Playlist?", _asked[0], StringComparison.Ordinal);
        Assert.StartsWith("/Zooid/Peer/Videos/aaaa/Segments/0.ts?", _asked[1], StringComparison.Ordinal);
        Assert.All(_asked, path =>
        {
            Assert.DoesNotContain("token", path, StringComparison.Ordinal);
            Assert.DoesNotContain("tv", path, StringComparison.Ordinal);
            Assert.DoesNotContain(_user.Id.ToString("N"), path, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("session=play", path, StringComparison.Ordinal);
        });
        Assert.Equal(1, _grants.Streaming("a"));
    }

    /// <summary>
    /// A play is left to this server, with nothing asked of the source, when the source does not transcode, or no play session is named.
    /// True: every play the source cannot take still works as it does without it.
    /// False: a source would be asked for what it never offered, or a player's request would be mixed with another's.
    /// </summary>
    /// <param name="offered">Whether the source transcodes.</param>
    /// <param name="query">The player's query.</param>
    [Theory]
    [InlineData(false, Player)]
    [InlineData(true, "?VideoCodec=h264&AudioStreamIndex=1")]
    public async Task AnswerAsync_CannotHandOver_IsLeftHere(bool offered, string query)
    {
        _offered = offered;

        Assert.Null(await Ask(LinkTranscodes.PlaylistAction, query));
        Assert.Null(await Ask(LinkTranscodes.SegmentAction, query));
        Assert.Empty(_asked);
    }

    /// <summary>
    /// The source transcodes for a user who may not transcode here, and for a play that starts just after it failed to answer once.
    /// True: transcoding can be off for every user here, and links still play.
    /// False: this server would take the play over, then refuse it.
    /// </summary>
    /// <param name="mayTranscode">Whether the user may transcode here.</param>
    /// <param name="down">Whether the source just failed to answer.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task AnswerAsync_OnlyTheSourceDecides(bool mayTranscode, bool down)
    {
        _user.SetPermission(PermissionKind.EnableVideoPlaybackTranscoding, mayTranscode);
        if (down)
        {
            _health.Failed("a");
        }

        Assert.IsType<ContentResult>(await Ask(LinkTranscodes.PlaylistAction, Player));
        Assert.IsType<LinkRelayResult>(await Ask(LinkTranscodes.SegmentAction, Player));
        Assert.False(_health.IsDown("a"));
    }

    /// <summary>
    /// A source that cannot be reached partway through keeps the play, and so does one that fails for a user who may not transcode here.
    /// True: the player asks again and the film goes on once the source is back.
    /// False: an ffmpeg here would start on a film it cannot read, or one its user may not start.
    /// </summary>
    /// <param name="answer">The error the source answers with, or null when it cannot be reached.</param>
    /// <param name="mayTranscode">Whether the user may transcode here.</param>
    [Theory]
    [InlineData(null, true)]
    [InlineData(HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    public async Task AnswerAsync_SourceAwayPartway_KeepsThePlay(HttpStatusCode? answer, bool mayTranscode)
    {
        _user.SetPermission(PermissionKind.EnableVideoPlaybackTranscoding, mayTranscode);
        await Ask(LinkTranscodes.PlaylistAction, Player);
        _source = _ => answer is not { } status ? throw new HttpRequestException("gone") : new HttpResponseMessage(status) { Content = new StringContent("no") };

        Assert.Equal(503, Assert.IsType<StatusCodeResult>(await Ask(LinkTranscodes.SegmentAction, Player)).StatusCode);

        _source = _ => Bytes("segment");
        Assert.IsType<LinkRelayResult>(await Ask(LinkTranscodes.SegmentAction, Player));
    }

    /// <summary>
    /// A playlist the source fails to give once is asked for again.
    /// True: one bad gateway as a film starts costs a moment.
    /// False: this server would transcode the whole film.
    /// </summary>
    [Fact]
    public async Task AnswerAsync_PlaylistFailsOnce_IsAskedForAgain()
    {
        _source = _ => _asked.Count == 1 ? new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("no") } : ControllerTestHarness.Json(Playlist);

        Assert.IsType<ContentResult>(await Ask(LinkTranscodes.PlaylistAction, Player));
        Assert.Equal(2, _asked.Count);
    }

    /// <summary>
    /// Segments come from the source even when it gave no playlist, or the player named no play session.
    /// True: a source that was away as a film started still transcodes it, and this server never does.
    /// False: one failed request would leave the whole film to this server.
    /// </summary>
    /// <param name="query">The player's query.</param>
    [Theory]
    [InlineData(Player)]
    [InlineData("?DeviceId=tv&VideoCodec=h264&AudioStreamIndex=1")]
    public async Task AnswerAsync_NoPlaylistFromTheSource_SegmentsStillAre(string query)
    {
        _source = _ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>") };
        Assert.Null(await Ask(LinkTranscodes.PlaylistAction, query));

        _source = _ => Bytes("segment");
        Assert.IsType<LinkRelayResult>(await Ask(LinkTranscodes.SegmentAction, query));
    }

    /// <summary>
    /// A subtitle or audio track inside the file goes to the source, a subtitle file beside the link is left out unless it must be burned in, and an audio file beside it is left to this server.
    /// True: the picture carries the subtitles the viewer picked.
    /// False: the source would burn in another track, or none.
    /// </summary>
    /// <param name="tracks">The tracks asked for.</param>
    /// <param name="handedOver">Whether the source is asked.</param>
    /// <param name="named">Whether the source is told of the subtitle.</param>
    [Theory]
    [InlineData("&SubtitleStreamIndex=2&SubtitleMethod=Encode", true, true)]
    [InlineData("&SubtitleStreamIndex=-1", true, true)]
    [InlineData("&SubtitleStreamIndex=3&SubtitleMethod=External", true, false)]
    [InlineData("&SubtitleStreamIndex=3&SubtitleMethod=Encode", true, true)]
    [InlineData("&SubtitleStreamIndex=3&AlwaysBurnInSubtitleWhenTranscoding=true", true, true)]
    [InlineData("&AudioStreamIndex=3", false, false)]
    public async Task AnswerAsync_Tracks_AreTheSourcesOwn(string tracks, bool handedOver, bool named)
    {
        var answer = await Ask(LinkTranscodes.PlaylistAction, (tracks.Contains("Audio", StringComparison.Ordinal) ? Player.Replace("&AudioStreamIndex=1", string.Empty, StringComparison.Ordinal) : Player) + tracks);

        Assert.Equal((handedOver, handedOver ? 1 : 0), (answer is not null, _asked.Count));
        Assert.Equal(named, _asked.Any(path => path.Contains("SubtitleStreamIndex", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// A source that refuses the playlist, sends one with a strange address, or refuses a segment hands the play back, and it stays here.
    /// True: a source that fails partway costs the viewer a segment's wait and no more.
    /// False: the play would end, or each segment would come from a different transcode.
    /// </summary>
    /// <param name="playlist">The source's playlist answer, or null for a good one.</param>
    [Theory]
    [InlineData("\"no\"")]
    [InlineData("{\"Playlist\":\"#EXTM3U\\nhttp://example.invalid/0.ts\\n\"}")]
    [InlineData(null)]
    public async Task AnswerAsync_SourceFails_PlayStaysHere(string? playlist)
    {
        _source = path => path.Contains("/Playlist?", StringComparison.Ordinal)
            ? ControllerTestHarness.Json(playlist ?? Playlist, playlist == "\"no\"" ? HttpStatusCode.Forbidden : HttpStatusCode.OK)
            : new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("no") };

        var listed = await Ask(LinkTranscodes.PlaylistAction, Player);
        var first = await Ask(LinkTranscodes.SegmentAction, Player);
        var asked = _asked.Count;
        var second = await Ask(LinkTranscodes.SegmentAction, Player);

        Assert.Equal(playlist is null, listed is not null);
        Assert.Null(first);
        Assert.Null(second);
        Assert.Equal(asked, _asked.Count);
    }

    /// <summary>
    /// A segment the source fails once is asked for again, and the play stays with the source.
    /// True: a moment's trouble does not start a second transcode on this server.
    /// False: both servers would transcode the rest of the film.
    /// </summary>
    /// <param name="answer">The error the source answers with, or null when the connection drops.</param>
    [Theory]
    [InlineData(null)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task AnswerAsync_SegmentFailsOnce_IsAskedForAgain(HttpStatusCode? answer)
    {
        var failed = false;
        _source = path =>
        {
            if (path.Contains("/Playlist?", StringComparison.Ordinal))
            {
                return ControllerTestHarness.Json(Playlist);
            }

            if (failed)
            {
                return Bytes("segment");
            }

            failed = true;
            return answer is not { } status ? throw new HttpRequestException("gone") : new HttpResponseMessage(status) { Content = new StringContent("no") };
        };

        await Ask(LinkTranscodes.PlaylistAction, Player);

        Assert.IsType<LinkRelayResult>(await Ask(LinkTranscodes.SegmentAction, Player));
        Assert.Equal(3, _asked.Count);
        Assert.False(_health.IsDown("a"));
    }

    /// <summary>
    /// A segment asked for as the player stops is not found, and starts nothing on either server, until the play goes on.
    /// True: both servers fall quiet when the viewer leaves.
    /// False: a transcode would start again and run for a minute with nobody watching.
    /// </summary>
    [Fact]
    public async Task AnswerAsync_SegmentAfterTheStop_StartsNothing()
    {
        await Ask(LinkTranscodes.PlaylistAction, Player);
        _source = _ =>
        {
            _transcoder.Ended("play");
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("gone") };
        };
        _asked.Clear();

        Assert.IsType<NotFoundResult>(await Ask(LinkTranscodes.SegmentAction, Player));
        Assert.IsType<NotFoundResult>(await Ask(LinkTranscodes.SegmentAction, Player));
        Assert.Single(_asked);

        _source = _ => Bytes("segment");
        _transcoder.GoesOn("play");
        Assert.IsType<LinkRelayResult>(await Ask(LinkTranscodes.SegmentAction, Player));
    }

    /// <summary>
    /// A play its source transcodes is shown as a transcode, with what the player asked for, until this server takes it over.
    /// True: the dashboard says what is happening.
    /// False: an admin would read direct play and think nothing transcodes.
    /// </summary>
    [Fact]
    public async Task ShownFor_IsThePlayTheSourceTranscodes()
    {
        Assert.Null(_transcoder.ShownFor("play"));

        await Ask(LinkTranscodes.PlaylistAction, Player + "&AudioCodec=aac,mp3&VideoBitrate=3000000&AudioBitrate=128000&MaxWidth=1280&TranscodeReasons=ContainerBitrateExceedsLimit");
        var info = _transcoder.ShownFor("play");
        Assert.Equal(("h264", "aac", 3128000, 1280, MediaBrowser.Model.Session.TranscodeReason.ContainerBitrateExceedsLimit), (info!.VideoCodec, info.AudioCodec, info.Bitrate, info.Width, info.TranscodeReasons));
        Assert.Null(_transcoder.ShownFor("other"));

        _source = _ => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("no") };
        Assert.Null(await Ask(LinkTranscodes.SegmentAction, Player));
        Assert.Null(_transcoder.ShownFor("play"));
    }

    private static HttpResponseMessage Bytes(string text)
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(text));
        content.Headers.ContentType = new("text/html");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private Task<IActionResult?> Ask(string action, string query) => _transcoder.AnswerAsync(Executing(action, query), Version, Link, _user.Id);

    private static ActionExecutingContext Executing(string action, string query)
    {
        var http = new DefaultHttpContext();
        http.Request.QueryString = new QueryString(query);
        http.Response.Body = new MemoryStream();
        var route = new RouteData();
        (route.Values["segmentId"], route.Values["container"]) = ("0", "ts");
        var context = new ActionContext(http, route, new ControllerActionDescriptor { ControllerName = LinkTranscodes.Controller, ActionName = action });
        return new ActionExecutingContext(context, new List<IFilterMetadata>(), new Dictionary<string, object?>(), new object());
    }

    /// <summary>A transcoder for one viewer of one source that transcodes.</summary>
    /// <param name="factory">Reaches the source.</param>
    /// <param name="grants">Where the viewer streams from.</param>
    /// <param name="viewer">The viewer.</param>
    /// <param name="server">The source's key.</param>
    /// <returns>The transcoder.</returns>
    internal static LinkTranscoder Over(Jellyfin.Plugin.Zooid.Services.Clients.ISourceServerClientFactory factory, LinkGrants grants, User viewer, string server)
    {
        var config = new PluginConfiguration();
        config.Servers.Add(new SourceServer { Key = server, Name = "Source", Url = "http://a:8096", Identity = new ConnectionIdentity { Accepted = true, ServerId = "source" } });
        var (access, accessStub) = InterfaceStub.Create<ILinkAccess>();
        accessStub.Answer(nameof(ILinkAccess.AllowsTranscoding), _ => true);
        var (users, usersStub) = InterfaceStub.Create<IUserManager>();
        usersStub.Answer(nameof(IUserManager.GetUserById), _ => viewer);
        var (media, mediaStub) = InterfaceStub.Create<IMediaSourceManager>();
        mediaStub.Answer(nameof(IMediaSourceManager.GetMediaStreams), _ => new List<MediaStream> { new() { Index = 0, Type = MediaStreamType.Video }, new() { Index = 1, Type = MediaStreamType.Audio } });
        var services = new ServiceCollection().AddSingleton(users).AddSingleton(media).BuildServiceProvider();
        return new LinkTranscoder(new FakeConfigManager(config), factory, access, grants, new LinkHealth(), services, NullLogger<LinkTranscoder>.Instance);
    }

    /// <summary>Asks a transcoder for a playlist, as a player does.</summary>
    /// <param name="transcoder">The transcoder.</param>
    /// <param name="link">The link played.</param>
    /// <param name="viewer">Who plays it.</param>
    /// <param name="play">The play session.</param>
    /// <returns>The answer.</returns>
    internal static Task<IActionResult?> AskPlaylist(LinkTranscoder transcoder, LinkEntry link, User viewer, string play)
        => transcoder.AnswerAsync(Executing(LinkTranscodes.PlaylistAction, Player.Replace("=play&", "=" + play + "&", StringComparison.Ordinal)), Version, link, viewer.Id);
}
