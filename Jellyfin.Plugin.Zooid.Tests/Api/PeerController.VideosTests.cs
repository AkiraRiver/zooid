using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Jellyfin.Plugin.Zooid.Api;
using Jellyfin.Plugin.Zooid.Models.Configuration;
using Jellyfin.Plugin.Zooid.Models.Peer;
using Jellyfin.Plugin.Zooid.Services.Catalog;
using Jellyfin.Plugin.Zooid.Services.Links;
using Jellyfin.Plugin.Zooid.Services.Peer;
using Jellyfin.Plugin.Zooid.Tests.Fakes;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Jellyfin.Plugin.Zooid.Tests.Api;

/// <summary>
/// The transcode routes serve only a proven server that may link and transcode here, only a file it is offered, and within its limits.
/// </summary>
public sealed class PeerControllerVideosTests : IDisposable
{
    private const string Viewer = "0123456789abcdef0123456789abcdef";
    private static readonly Guid ItemId = Guid.Parse("11111111111111111111111111111111");
    private static readonly Guid Library = Guid.Parse("44444444444444444444444444444444");

    private readonly ControllerTestHarness _harness = new();
    private readonly LinkSessions _sessions = new();
    private readonly HlsHost _hls = new();
    private readonly SourceServer _peer;

    /// <summary>
    /// Initializes a new instance of the <see cref="PeerControllerVideosTests"/> class, with a paired peer that may link and transcode, and one film on disk.
    /// </summary>
    public PeerControllerVideosTests()
    {
        _peer = _harness.AddPeer(ServerMode.Sync);
        (_peer.AllowLinking, _peer.LinkTranscoding) = (true, true);
        _peer.OfferedLibraryIds.Add(Library.ToString("N"));
        var file = Path.Combine(_harness.TempDir, "Film.mkv");
        File.WriteAllBytes(file, new byte[10]);
        _harness.LibraryStub.Answer(nameof(ILibraryManager.GetItemById), args => args[0] is Guid id && id == ItemId ? new Movie { Id = ItemId, Path = file } : null);
        _harness.LibraryStub.Answer(nameof(ILibraryManager.GetCollectionFolders), _ => new List<Folder> { new() { Id = Library } });
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _hls.Dispose();
        _harness.Dispose();
    }

    /// <summary>
    /// A server allowed to transcode here gets the playlist and a segment, and holds one stream.
    /// True: the linking server's player is served by this server's transcode and counted once.
    /// False: a transcode would not start, or would pass the stream limit by.
    /// </summary>
    [Fact]
    public async Task AllowedServer_GetsPlaylistAndSegment()
    {
        var (playlist, _) = await Ask(c => c.TranscodePlaylist(ItemId, Viewer, "s", Policy(), _hls.Transcodes));
        var (segment, body) = await AskSegment(0, "ts");

        Assert.StartsWith("#EXTM3U", Assert.IsType<PeerTranscodePlaylist>(Assert.IsType<OkObjectResult>(playlist).Value).Playlist, StringComparison.Ordinal);
        Assert.IsType<EmptyResult>(segment);
        Assert.StartsWith(ItemId.ToString("N") + "|main|0|ts|", body, StringComparison.Ordinal);
        Assert.Equal(1, _sessions.CountForPeer(_peer.Key));
    }

    /// <summary>
    /// Both routes refuse an unsigned caller, a server that may not link or transcode, a file it is not offered, and a request with no viewer or session.
    /// True: a transcode is held to every rule a stream of the file is.
    /// False: a server refused the file could still have it transcoded.
    /// </summary>
    /// <param name="why">What is wrong with the request.</param>
    [Theory]
    [InlineData("unsigned")]
    [InlineData("linking")]
    [InlineData("transcoding")]
    [InlineData("library")]
    [InlineData("item")]
    [InlineData("viewer")]
    [InlineData("session")]
    public async Task WhatAStreamRefuses_IsRefused(string why)
    {
        var item = why == "item" ? Guid.NewGuid() : ItemId;
        var viewer = why == "viewer" ? null : Viewer;
        var session = why == "session" ? null : "s";
        var signedBy = why == "unsigned" ? null : ControllerTestHarness.PeerId;
        _peer.AllowLinking = why != "linking";
        _peer.LinkTranscoding = why != "transcoding";
        if (why == "library")
        {
            _peer.OfferedLibraryIds.Clear();
        }

        var (playlist, _) = await Ask(c => c.TranscodePlaylist(item, viewer, session, Policy(), _hls.Transcodes), signedBy);
        var (segment, body) = await Ask(async c => (ActionResult)await c.TranscodeSegment(item, 0, "ts", viewer, session, Policy(), _sessions, _hls.Transcodes), signedBy);

        Assert.All(new[] { playlist, segment }, r => Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsAssignableFrom<IStatusCodeActionResult>(r).StatusCode));
        Assert.Equal((string.Empty, 0), (body, _sessions.Count()));
    }

    /// <summary>
    /// A segment that is not one, in a container Jellyfin does not segment to, is not found.
    /// True: only a segment's name reaches Jellyfin's action.
    /// False: a caller could ask Jellyfin for a file of its choosing.
    /// </summary>
    /// <param name="segment">The segment.</param>
    /// <param name="container">The container.</param>
    [Theory]
    [InlineData(-2, "ts")]
    [InlineData(0, "m3u8")]
    [InlineData(0, "TS")]
    public async Task Segment_ThatIsNone_IsNotFound(int segment, string container)
        => Assert.IsType<NotFoundResult>((await AskSegment(segment, container)).Result);

    /// <summary>
    /// A second viewer past the connection's stream limit is refused, and the first goes on.
    /// True: Link streams at once holds for transcodes too.
    /// False: a limit of one would let every viewer transcode here.
    /// </summary>
    [Fact]
    public async Task StreamLimit_HoldsForTranscodes()
    {
        _peer.LinkMaxStreams = 1;

        var (first, _) = await AskSegment(0, "ts");
        var (other, _) = await AskSegment(0, "ts", "ffffffffffffffffffffffffffffffff");
        var (again, _) = await AskSegment(1, "ts");

        Assert.IsType<EmptyResult>(first);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsAssignableFrom<IStatusCodeActionResult>(other).StatusCode);
        Assert.IsType<EmptyResult>(again);
    }

    /// <summary>
    /// A subtitle and a font are named by their place in the file, are the allowed viewer's alone, and count as no stream.
    /// True: the linking server gets the track its player asked for.
    /// False: a film with a sound file beside it would send the wrong track, or a server refused the film would get its subtitles.
    /// </summary>
    /// <param name="linking">Whether the connection may link.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tracks_AreSentToAnAllowedServerOnly(bool linking)
    {
        (_peer.AllowLinking, _peer.LinkTranscoding) = (linking, false);

        var (subtitle, text) = await AskSubtitle(2, "vtt");
        var (font, face) = await Ask(async c => (ActionResult)await c.TrackAttachment(ItemId, 5, Viewer, Policy(), _hls.Tracks));

        if (linking)
        {
            Assert.All(new[] { subtitle, font }, r => Assert.IsType<EmptyResult>(r));
            Assert.Equal($"{ItemId:N}|{ItemId:N}|3|vtt|10|20|True|False", text);
            Assert.Equal($"{ItemId:N}|{ItemId:N}|5", face);
        }
        else
        {
            Assert.All(new[] { subtitle, font }, r => Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsAssignableFrom<IStatusCodeActionResult>(r).StatusCode));
            Assert.Equal((string.Empty, string.Empty), (text, face));
        }

        Assert.Equal(0, _sessions.Count());
    }

    /// <summary>
    /// A place that holds no subtitle, and a format that is none, are not found.
    /// True: only a subtitle's name reaches Jellyfin's action.
    /// False: a caller could ask Jellyfin for something else.
    /// </summary>
    /// <param name="place">The place.</param>
    /// <param name="format">The format.</param>
    [Theory]
    [InlineData(-1, "vtt")]
    [InlineData(0, "vtt")]
    [InlineData(9, "vtt")]
    [InlineData(2, "../x")]
    public async Task Subtitle_ThatIsNone_IsNotFound(int place, string format)
        => Assert.IsType<NotFoundResult>((await AskSubtitle(place, format)).Result);

    /// <summary>
    /// The speed test sends as many bytes as asked, within its limit, to a connected server only.
    /// True: a friend's server can measure the way here.
    /// False: a stranger could have this server send, or one call could ask for bytes without end.
    /// </summary>
    /// <param name="bytes">How many bytes are asked for.</param>
    /// <param name="signed">Whether the call is signed.</param>
    /// <param name="status">The refusal's status, or 0 when it is sent.</param>
    [Theory]
    [InlineData(100_000, true, 0)]
    [InlineData(0, true, 400)]
    [InlineData(PeerSpeedSource.MaxBytes + 1, true, 400)]
    [InlineData(100_000, false, 403)]
    public async Task Speed_SendsWhatIsAskedWithinItsLimit(int bytes, bool signed, int status)
    {
        long? sent = null;
        var (result, _) = await Ask(
            async c =>
            {
                var answer = (ActionResult)await c.Speed(bytes, new PeerSpeedSource());
                sent = c.Response.Body.Length;
                return answer;
            },
            signed ? ControllerTestHarness.PeerId : null);

        Assert.Equal(status == 0 ? bytes : 0, sent);
        Assert.Equal(status, (result as IStatusCodeActionResult)?.StatusCode ?? 0);
    }

    private Task<(ActionResult Result, string Body)> AskSubtitle(int place, string format)
        => Ask(async c => (ActionResult)await c.TrackSubtitle(ItemId, place, format, Viewer, 10, 20, true, false, Policy(), _hls.Tracks));

    private LinkPolicy Policy()
        => new(_harness.Library, _harness.UserManager, new CatalogService(_harness.Library, InterfaceStub.Create<MediaBrowser.Controller.Dto.IDtoService>().Proxy, _harness.UserManager, _harness.Config), _sessions);

    private Task<(ActionResult Result, string Body)> AskSegment(int segment, string container, string viewer = Viewer)
        => Ask(async c => (ActionResult)await c.TranscodeSegment(ItemId, segment, container, viewer, "s", Policy(), _sessions, _hls.Transcodes));

    private async Task<(ActionResult Result, string Body)> Ask(Func<PeerController, Task<ActionResult<PeerTranscodePlaylist>>> call, string? signedBy = ControllerTestHarness.PeerId)
        => await Ask(async c => (await call(c)).Result!, signedBy);

    private async Task<(ActionResult Result, string Body)> Ask(Func<PeerController, Task<ActionResult>> call, string? signedBy = ControllerTestHarness.PeerId)
    {
        var controller = _harness.PeerRoutes(signedBy);
        var http = _hls.Request("?VideoCodec=h264&runtimeTicks=0&actualSegmentLengthTicks=60000000");
        var body = (MemoryStream)http.Response.Body;
        http.RequestServices = new Both(_harness.Services(), http.RequestServices);
        foreach (var (key, value) in controller.HttpContext.Items)
        {
            http.Items[key] = value;
        }

        controller.ControllerContext = new ControllerContext { HttpContext = http };
        var result = await call(controller);
        return (result, Encoding.UTF8.GetString(body.ToArray()));
    }

    /// <summary>Resolves from the plugin's services, then from the server's.</summary>
    private sealed class Both(IServiceProvider first, IServiceProvider second) : IServiceProvider
    {
        public object? GetService(Type serviceType) => first.GetService(serviceType) ?? second.GetService(serviceType);
    }
}
