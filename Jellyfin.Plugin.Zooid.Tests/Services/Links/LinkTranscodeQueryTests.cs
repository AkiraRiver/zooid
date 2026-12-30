using System.Linq;
using Jellyfin.Plugin.Zooid.Services.Links;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyfin.Plugin.Zooid.Tests.Services.Links;

/// <summary>
/// Only what shapes a transcode crosses between two servers, and never a token, a device, an item, or a live stream.
/// </summary>
public sealed class LinkTranscodeQueryTests
{
    /// <summary>
    /// The values that shape a transcode are kept in any casing, and every other value is left out.
    /// True: the source transcodes to what the player asked for and learns nothing else.
    /// False: a player's token would reach another server, or a caller could name another item or a live stream there.
    /// </summary>
    [Fact]
    public void Pick_KeepsWhatShapesTheTranscodeAndNothingElse()
    {
        var query = Query("?DeviceId=d&MediaSourceId=m&ApiKey=secret&api_key=secret&PlaySessionId=p&LiveStreamId=l&Params=a;b&Static=true&Tag=t&StartTimeTicks=5&viewerId=v&session=s"
            + "&VideoCodec=h264,hevc&videobitrate=4000000&h264-level=41&hevc-rangetype=SDR,HDR10&TranscodeReasons=ContainerNotSupported,%20AudioCodecNotSupported&runtimeTicks=0");

        var picked = LinkTranscodeQuery.Pick(query)!;

        Assert.Equal(
            new[] { "TranscodeReasons", "VideoCodec", "h264-level", "hevc-rangetype", "runtimeTicks", "videobitrate" },
            picked.Keys.Order(System.StringComparer.Ordinal).ToArray());
        Assert.Equal("h264,hevc", picked["videocodec"]);
    }

    /// <summary>
    /// A value with a character no such value has refuses the whole request.
    /// True: a caller cannot put an option of its own into the source's ffmpeg arguments.
    /// False: the source would run what another server wrote.
    /// </summary>
    /// <param name="value">The value, URL encoded.</param>
    [Theory]
    [InlineData("h264%22%20-f")]
    [InlineData("a%0Ab")]
    [InlineData("..%2F..")]
    [InlineData("a%3Bb")]
    public void Pick_ValueWithAnotherCharacter_IsRefused(string value)
        => Assert.Null(LinkTranscodeQuery.Pick(Query("?h264-profile=" + value)));

    /// <summary>
    /// Named values are left out, a repeated value reads as its first, and an empty one is dropped.
    /// True: the source reads the same values Jellyfin would here.
    /// False: the two servers would transcode one play differently.
    /// </summary>
    [Fact]
    public void Pick_LeavesOutNamedAndEmpty_AndReadsTheFirst()
    {
        var picked = LinkTranscodeQuery.Pick(Query("?MaxWidth=1280&MaxWidth=640&AudioCodec=&runtimeTicks=9"), LinkTranscodeQuery.StartKey)!;

        var only = Assert.Single(picked);
        Assert.Equal(("MaxWidth", "1280"), (only.Key, only.Value));
    }

    /// <summary>
    /// Values written as a query string read back the same.
    /// True: a value with a comma or a space arrives whole.
    /// False: the source would read part of a value.
    /// </summary>
    [Fact]
    public void Write_ReadsBackTheSame()
    {
        var picked = LinkTranscodeQuery.Pick(Query("?VideoCodec=h264,hevc&TranscodeReasons=A,%20B"))!;

        var again = LinkTranscodeQuery.Pick(Query(LinkTranscodeQuery.Write(picked)));

        Assert.Equal(picked, again);
    }

    private static IQueryCollection Query(string query)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString(query);
        return context.Request.Query;
    }
}
