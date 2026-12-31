using System;
using Jellyfin.Plugin.Zooid.Services.Links;
using Xunit;

namespace Jellyfin.Plugin.Zooid.Tests.Services.Links;

/// <summary>
/// A playlist crosses between two servers with neither server's values in it, and only ever sends a player back to this server.
/// </summary>
public sealed class LinkTranscodePlaylistTests
{
    private const string FromSource = "#EXTM3U\r\n#EXT-X-PLAYLIST-TYPE:VOD\r\n#EXT-X-MAP:URI=\"hls1/main/-1.mp4?DeviceId=there&runtimeTicks=0&actualSegmentLengthTicks=0\"\r\n"
        + "#EXTINF:6.000000, nodesc\r\nhls1/main/0.mp4?DeviceId=there&PlaySessionId=there&runtimeTicks=0&actualSegmentLengthTicks=60000000\r\n#EXT-X-ENDLIST\r\n";

    /// <summary>
    /// The source's query is replaced by the player's, with each segment's own start and length kept.
    /// True: the player asks this server for each segment with its own token, and the source seeks to the right place.
    /// False: a player would lose its token, or a segment its place in the film.
    /// </summary>
    [Fact]
    public void WithQuery_ReplacesTheQueryAndKeepsTheTimes()
    {
        var stripped = LinkTranscodePlaylist.WithQuery(FromSource, string.Empty);
        var dressed = LinkTranscodePlaylist.WithQuery(stripped, "?ApiKey=mine&PlaySessionId=here");

        Assert.DoesNotContain("there", stripped, StringComparison.Ordinal);
        Assert.Equal(
            "#EXTM3U\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-MAP:URI=\"hls1/main/-1.mp4?ApiKey=mine&PlaySessionId=here&runtimeTicks=0&actualSegmentLengthTicks=0\"\n"
            + "#EXTINF:6.000000, nodesc\nhls1/main/0.mp4?ApiKey=mine&PlaySessionId=here&runtimeTicks=0&actualSegmentLengthTicks=60000000\n#EXT-X-ENDLIST\n",
            dressed);
    }

    /// <summary>
    /// A playlist with any address but a segment's, or none at all, is refused.
    /// True: another server cannot send a player, with its token, to an address of its choosing.
    /// False: a source could collect the tokens of this server's users.
    /// </summary>
    /// <param name="playlist">The playlist.</param>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("<html></html>")]
    [InlineData("#EXTM3U\nhttp://example.invalid/0.ts?runtimeTicks=0&actualSegmentLengthTicks=1\n")]
    [InlineData("#EXTM3U\n//example.invalid/hls1/main/0.ts?runtimeTicks=0&actualSegmentLengthTicks=1\n")]
    [InlineData("#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"http://example.invalid/k\"\n")]
    [InlineData("#EXTM3U\n#EXT-X-MAP:URI=\"http://example.invalid/i.mp4\"\n")]
    [InlineData("#EXTM3U\nhls1/main/0.exe?runtimeTicks=0&actualSegmentLengthTicks=1\n")]
    [InlineData("#EXTM3U\nhls1/main/0.ts\n")]
    public void WithQuery_AnyOtherAddress_IsRefused(string? playlist)
        => Assert.Null(LinkTranscodePlaylist.WithQuery(playlist, "?ApiKey=mine"));

    /// <summary>
    /// A master playlist loses what it says the video is, and keeps its address, bandwidth, subtitles, and every other line.
    /// True: a player takes the source's transcode whatever the file itself holds.
    /// False: a browser with no HEVC would turn down H.264 that is labelled HEVC.
    /// </summary>
    [Fact]
    public void WithoutFormat_LeavesOutTheVideosFormat()
    {
        const string Master = "#EXTM3U\r\n#EXT-X-STREAM-INF:BANDWIDTH=3000,AVERAGE-BANDWIDTH=3000,VIDEO-RANGE=PQ,CODECS=\"hvc1.2.4.L150,mp4a.40.2\",RESOLUTION=3840x2160,FRAME-RATE=24,SUBTITLES=\"subs\"\r\nmain.m3u8?VideoCodec=h264\r\n#EXT-X-STREAM-INF:BANDWIDTH=1,CODECS=\"hvc1\"\r\n#EXT-X-IMAGE-STREAM-INF:RESOLUTION=320x180";

        Assert.Equal(
            "#EXTM3U\r\n#EXT-X-STREAM-INF:BANDWIDTH=3000,AVERAGE-BANDWIDTH=3000,SUBTITLES=\"subs\"\r\nmain.m3u8?VideoCodec=h264\r\n#EXT-X-STREAM-INF:BANDWIDTH=1\r\n#EXT-X-IMAGE-STREAM-INF:RESOLUTION=320x180",
            LinkTranscodePlaylist.WithoutFormat(Master));
    }
}
