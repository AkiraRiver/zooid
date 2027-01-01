using System.Diagnostics;
using Jellyfin.Plugin.Zooid.Services.Links;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Zooid.Tests.Services.Links;

/// <summary>
/// The dashboards show what the source's ffmpeg does, and only reasons that are true.
/// </summary>
public class LinkTranscodeStateTests
{
    private static readonly MediaStream Video = new() { Type = MediaStreamType.Video, Codec = "hevc", Width = 1920, Height = 800 };
    private static readonly MediaStream Audio = new() { Type = MediaStreamType.Audio, Codec = "eac3", Channels = 6 };

    /// <summary>
    /// Direct play is said to have failed only when nothing else explains the transcode and the player did try it.
    /// True: a viewer who picks a lower quality reads that the bitrate was over the limit.
    /// False: the dashboard would name an error that never happened.
    /// </summary>
    /// <param name="asked">The reasons in the request.</param>
    /// <param name="tried">Whether the player tried direct play just before.</param>
    /// <param name="expected">The reasons shown.</param>
    [Theory]
    [InlineData("ContainerBitrateExceedsLimit, DirectPlayError", false, TranscodeReason.ContainerBitrateExceedsLimit)]
    [InlineData("ContainerBitrateExceedsLimit,DirectPlayError", true, TranscodeReason.ContainerBitrateExceedsLimit)]
    [InlineData("DirectPlayError", false, default(TranscodeReason))]
    [InlineData("DirectPlayError", true, TranscodeReason.DirectPlayError)]
    [InlineData("VideoCodecNotSupported", false, TranscodeReason.VideoCodecNotSupported)]
    [InlineData("nonsense", true, default(TranscodeReason))]
    [InlineData(null, true, default(TranscodeReason))]
    public void Reasons_AreTheTrueOnes(string? asked, bool tried, TranscodeReason expected)
        => Assert.Equal(expected, LinkTranscodeState.Reasons(asked, tried));

    /// <summary>
    /// The state is read from Jellyfin's own ffmpeg command, crosses as a header, and replaces what the player asked for.
    /// True: both dashboards show the codec, the hardware, the speed, and the progress of the source.
    /// False: they would show a guess.
    /// </summary>
    [Fact]
    public void Of_CrossesAndShowsWhatRuns()
    {
        using var process = new Process { StartInfo = new ProcessStartInfo("ffmpeg", "-i x -codec:v:0 h264_qsv -preset 7 -codec:a:0 libfdk_aac -ac 2 -f hls") };
        using var job = new TranscodingJob(NullLogger<TranscodingJob>.Instance) { Process = process, Framerate = 212.5f, CompletionPercentage = 12.3, BitRate = 4100000 };

        var state = LinkTranscodeState.Parse(LinkTranscodeState.Of(job)!.Write())!;
        var shown = state.Over(Asked(), Video, Audio);

        Assert.Equal(new LinkTranscodeState("h264_qsv", "libfdk_aac", 212.5f, 12.3, 4100000), state);
        Assert.Equal(("h264", "aac", HardwareAccelerationType.qsv, 4100000, 212.5f, 12.3), (shown.VideoCodec, shown.AudioCodec, shown.HardwareAccelerationType, shown.Bitrate, shown.Framerate, shown.CompletionPercentage));
        Assert.Equal((1280, 532, 2, false, false), (shown.Width, shown.Height, shown.AudioChannels, shown.IsVideoDirect, shown.IsAudioDirect));
    }

    /// <summary>
    /// A track that is copied shows as the file's own.
    /// True: a play that only changes the sound shows as direct streaming.
    /// False: it would look like a full transcode, which loads a server far more.
    /// </summary>
    [Fact]
    public void Over_CopiedVideo_IsTheFilesOwn()
    {
        var shown = new LinkTranscodeState("copy", "aac", null, null, null).Over(Asked(), Video, Audio);

        Assert.Equal(("hevc", "aac", true, false, 1920, HardwareAccelerationType.none), (shown.VideoCodec, shown.AudioCodec, shown.IsVideoDirect, shown.IsAudioDirect, shown.Width, shown.HardwareAccelerationType));
    }

    /// <summary>
    /// A header that is missing, or that no source writes, is left aside.
    /// True: an older source still plays, and nothing odd reaches the dashboard.
    /// False: text from another server would be shown as it came.
    /// </summary>
    /// <param name="value">The header's value.</param>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("<b>;aac;;;")]
    [InlineData("h264;aac;1;2;3;4")]
    public void Parse_Other_IsNull(string? value) => Assert.Null(LinkTranscodeState.Parse(value));

    private static TranscodingInfo Asked()
        => LinkTranscodeState.Asked(new QueryCollection(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery("?VideoCodec=av1,h264&AudioCodec=opus&VideoBitrate=3000000&AudioBitrate=128000&MaxWidth=1280&TranscodingMaxAudioChannels=2")), Video, Audio, false);
}
