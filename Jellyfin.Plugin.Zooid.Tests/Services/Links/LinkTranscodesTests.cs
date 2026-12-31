using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Jellyfin.Plugin.Zooid.Models.Configuration;
using Jellyfin.Plugin.Zooid.Models.Peer;
using Jellyfin.Plugin.Zooid.Services.Links;
using Jellyfin.Plugin.Zooid.Tests.Fakes;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.AspNetCore.Http;
using Siphonophore.Stolon;
using Xunit;

namespace Jellyfin.Plugin.Zooid.Tests.Services.Links;

/// <summary>
/// The source runs Jellyfin's own HLS actions for a linking server, only for the item it checked and as the user it plays as.
/// </summary>
public sealed class LinkTranscodesTests
{
    private const string Session = "sssssssssssssssssssssssssssssss1";
    private static readonly Guid Item = Guid.Parse("11111111111111111111111111111111");
    private static readonly Guid User = Guid.Parse("22222222222222222222222222222222");

    /// <summary>
    /// The playlist comes from Jellyfin's action, for the checked item, with none of this server's own query in it.
    /// True: the linking server gets the segments this server will really make.
    /// False: this server's device or session would leave it, or another item would be listed.
    /// </summary>
    [Fact]
    public async Task PlaylistAsync_ListsTheCheckedItemWithNoQueryOfItsOwn()
    {
        using var host = new HlsHost();
        var context = host.Request("?MediaSourceId=33333333333333333333333333333333&VideoCodec=h264&viewerId=v&session=s");

        var playlist = await host.Transcodes.PlaylistAsync(context, Item, Session, User);

        Assert.Equal(
            "#EXTM3U\n#EXTINF:6.000000, nodesc\nhls1/main/0.ts?runtimeTicks=0&actualSegmentLengthTicks=60000000\n#EXTINF:6.000000, nodesc\nhls1/main/1.ts?runtimeTicks=60000000&actualSegmentLengthTicks=60000000\n",
            playlist);
        Assert.Equal((0L, null, null), (context.Response.Body.Length, context.Response.ContentLength, context.Response.ContentType));
        Assert.Equal(("/Zooid/Peer/Videos/x", "s"), (context.Request.Path.Value, context.Request.Query["session"].ToString()));
        Assert.Null(context.User.FindFirst("Jellyfin-UserId"));
    }

    /// <summary>
    /// A segment is made by Jellyfin's action as the Plays as user, and written as the answer, with or without a speed.
    /// True: this server reads, transcodes, and sends, under its own user's rules.
    /// False: the segment would be made for nobody, for another item, or under the caller's own device and session.
    /// </summary>
    /// <param name="limited">Whether a speed is given.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SegmentAsync_WritesJellyfinsSegmentAsThePlaysAsUser(bool limited)
    {
        using var host = new HlsHost();
        var context = host.Request("?DeviceId=mine&PlaySessionId=mine&LiveStreamId=mine&Params=mine&ApiKey=mine&VideoCodec=h264&runtimeTicks=60000000&actualSegmentLengthTicks=60000000");
        var body = context.Response.Body;

        var written = await host.Transcodes.SegmentAsync(context, Item, 1, "ts", Session, User, limited ? new SpeedBucket(1_000_000_000, 1) : null);

        var said = Encoding.UTF8.GetString(((MemoryStream)body).ToArray()).Split('|');
        Assert.True(written);
        Assert.Same(body, context.Response.Body);
        Assert.Equal((200, "video/mp2t"), (context.Response.StatusCode, context.Response.ContentType));
        Assert.Equal(new[] { Item.ToString("N"), "main", "1", "ts", "60000000", User.ToString("N") }, said[..6]);
        Assert.StartsWith("/Videos/" + Item.ToString("N") + "/hls1/main/1.ts?", said[6], StringComparison.Ordinal);
        Assert.DoesNotContain("mine", said[6], StringComparison.Ordinal);
        Assert.Contains("PlaySessionId=" + Session, said[6], StringComparison.Ordinal);
    }

    /// <summary>
    /// Tracks named by their place inside the file reach Jellyfin under this server's own indexes, and a place with no track is refused.
    /// True: the viewer hears and reads the tracks they picked, whatever files lie beside the film on either server.
    /// False: a server with an audio file beside the film would transcode the wrong track.
    /// </summary>
    [Fact]
    public async Task SegmentAsync_Tracks_AreReadByTheirPlaceInTheFile()
    {
        using var host = new HlsHost();
        var context = host.Request("?AudioStreamIndex=1&SubtitleStreamIndex=-1&runtimeTicks=0&actualSegmentLengthTicks=1");
        var missing = host.Request("?AudioStreamIndex=9&runtimeTicks=0&actualSegmentLengthTicks=1");

        var written = await host.Transcodes.SegmentAsync(context, Item, 0, "ts", Session, User, null);
        var refused = await host.Transcodes.SegmentAsync(missing, Item, 0, "ts", Session, User, null);

        var said = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        Assert.Equal((true, false), (written, refused));
        Assert.Contains("AudioStreamIndex=2", said, StringComparison.Ordinal);
        Assert.Contains("SubtitleStreamIndex=-1", said, StringComparison.Ordinal);
    }

    /// <summary>
    /// A server with no HLS action, a value Jellyfin refuses, and a value no transcode has all give nothing.
    /// True: the linking server is told, and transcodes the play itself.
    /// False: a Jellyfin that renamed its action would break every play, or an error page would be read as a playlist.
    /// </summary>
    /// <param name="withHls">Whether the server has the action.</param>
    /// <param name="query">The query.</param>
    [Theory]
    [InlineData(false, "?VideoCodec=h264")]
    [InlineData(true, "?VideoCodec=H264")]
    [InlineData(true, "?VideoCodec=h264%22")]
    public async Task PlaylistAsync_WhatJellyfinCannotServe_GivesNothing(bool withHls, string query)
    {
        using var host = new HlsHost(withHls);
        var context = host.Request(query);

        var playlist = await host.Transcodes.PlaylistAsync(context, Item, Session, null);

        Assert.Null(playlist);
        Assert.Equal((200, 0L), (context.Response.StatusCode, context.Response.Body.Length));
    }

    /// <summary>
    /// The play session differs for each connection, viewer, item, and session there.
    /// True: Jellyfin never reuses the file one viewer transcodes for another viewer's request.
    /// False: a server could read a file it was not offered by naming a play session that transcodes it.
    /// </summary>
    [Fact]
    public void SessionFor_IsBoundToEveryPart()
    {
        var a = new SourceServer { Key = "a" };
        var ids = new[]
        {
            LinkTranscodes.SessionFor(a, "v", Item, "s"),
            LinkTranscodes.SessionFor(new SourceServer { Key = "b" }, "v", Item, "s"),
            LinkTranscodes.SessionFor(a, "w", Item, "s"),
            LinkTranscodes.SessionFor(a, "v", User, "s"),
            LinkTranscodes.SessionFor(a, "v", Item, "t")
        };

        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.Equal(ids[0], LinkTranscodes.SessionFor(a, "v", Item, "s"));
    }

    /// <summary>
    /// A stop report ends the viewer's own transcode, any other keeps it, and neither touches a play this server does not transcode.
    /// True: ffmpeg ends as the viewer stops, and a paused player finds its transcode still there.
    /// False: transcodes would pile up, or a pause of a minute would start the film's transcode again.
    /// </summary>
    /// <param name="happened">What the report says.</param>
    /// <param name="running">Whether this server transcodes the play.</param>
    /// <param name="expected">The call made to Jellyfin, or null for none.</param>
    [Theory]
    [InlineData(LinkPlaybackEvent.Stop, true, nameof(ITranscodeManager.KillTranscodingJobs))]
    [InlineData(LinkPlaybackEvent.Progress, true, nameof(ITranscodeManager.PingTranscodingJob))]
    [InlineData(LinkPlaybackEvent.Stop, false, null)]
    [InlineData(LinkPlaybackEvent.Progress, false, null)]
    public async Task ReportAsync_EndsOrKeepsTheViewersTranscode(LinkPlaybackEvent happened, bool running, string? expected)
    {
        using var host = new HlsHost();
        var peer = new SourceServer { Key = "a" };
        host.Manager.Answer(nameof(ITranscodeManager.GetTranscodingJob), args => running && args[0] is string s && s == LinkTranscodes.SessionFor(peer, "v", Item, "s")
            ? System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(TranscodingJob))
            : null);
        host.Manager.Answer(nameof(ITranscodeManager.KillTranscodingJobs), _ => Task.CompletedTask);

        await host.Transcodes.ReportAsync(peer, new PeerPlaybackReport { Event = happened, ItemId = Item.ToString("N"), ViewerId = "v", PlaySessionId = "s", IsPaused = true });

        var made = host.Manager.Calls.Where(c => c.Name != nameof(ITranscodeManager.GetTranscodingJob)).ToList();
        Assert.Equal(expected, made.SingleOrDefault().Name);
        Assert.All(made, call => Assert.Contains(LinkTranscodes.SessionFor(peer, "v", Item, "s"), call.Args));
    }

    /// <summary>
    /// A player that goes on under a new play session leaves no transcode behind, and another player's is not touched.
    /// True: picking a new quality ends the old transcode.
    /// False: both would run, or one viewer's change would stop another's film.
    /// </summary>
    [Fact]
    public async Task ReportAsync_NewPlaySession_EndsTheOneItReplaces()
    {
        using var host = new HlsHost();
        var peer = new SourceServer { Key = "a" };
        host.Manager.Answer(nameof(ITranscodeManager.GetTranscodingJob), _ => System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(TranscodingJob)));
        host.Manager.Answer(nameof(ITranscodeManager.KillTranscodingJobs), _ => Task.CompletedTask);

        Task Report(string player, string play) => host.Transcodes.ReportAsync(peer, new PeerPlaybackReport { Event = LinkPlaybackEvent.Progress, ItemId = Item.ToString("N"), ViewerId = "v", SessionKey = player, PlaySessionId = play });
        await Report("tv", "one");
        await Report("phone", "other");
        await Report("tv", "one");
        await Report("tv", "two");

        var killed = Assert.Single(host.Manager.Calls, c => c.Name == nameof(ITranscodeManager.KillTranscodingJobs));
        Assert.Contains(LinkTranscodes.SessionFor(peer, "v", Item, "one"), killed.Args);
    }

    /// <summary>
    /// A late stop of what a player left, sent once or twice, ends nothing but that, and a play with no transcode here ends none.
    /// True: a viewer who picks a quality keeps the transcode it started.
    /// False: the new transcode would be killed seconds in and its segments deleted, so the picture stops.
    /// </summary>
    [Fact]
    public async Task ReportAsync_LateStopOfTheOldPlay_LeavesTheNewTranscode()
    {
        using var host = new HlsHost();
        var peer = new SourceServer { Key = "a" };
        var running = new[] { "new", "next" }.Select(play => LinkTranscodes.SessionFor(peer, "v", Item, play)).ToHashSet();
        host.Manager.Answer(nameof(ITranscodeManager.GetTranscodingJob), args => running.Contains((string)args[0]!) ? System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(TranscodingJob)) : null);
        host.Manager.Answer(nameof(ITranscodeManager.KillTranscodingJobs), _ => Task.CompletedTask);

        Task Report(LinkPlaybackEvent kind, string play) => host.Transcodes.ReportAsync(peer, new PeerPlaybackReport { Event = kind, ItemId = Item.ToString("N"), ViewerId = "v", SessionKey = "tv", PlaySessionId = play });
        await Report(LinkPlaybackEvent.Start, "direct");
        await Report(LinkPlaybackEvent.Start, "new");
        await Report(LinkPlaybackEvent.Stop, "direct");
        await Report(LinkPlaybackEvent.Stop, "direct");
        await Report(LinkPlaybackEvent.Start, "direct");
        Assert.DoesNotContain(host.Manager.Calls, c => c.Name == nameof(ITranscodeManager.KillTranscodingJobs));

        await Report(LinkPlaybackEvent.Stop, "new");
        Assert.Contains(LinkTranscodes.SessionFor(peer, "v", Item, "new"), Assert.Single(host.Manager.Calls, c => c.Name == nameof(ITranscodeManager.KillTranscodingJobs)).Args);
    }
}
