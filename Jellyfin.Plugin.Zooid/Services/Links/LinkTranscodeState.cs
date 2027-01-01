using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// What a source's ffmpeg does for one play, so the dashboards of both servers show that and not a guess. It crosses between two
/// servers as one header on each segment.
/// </summary>
/// <param name="Video">The encoder of the video, <c>copy</c> when it is sent as it is, or empty.</param>
/// <param name="Audio">The encoder of the audio, <c>copy</c> when it is sent as it is, or empty.</param>
/// <param name="Framerate">How many frames ffmpeg makes each second, or null.</param>
/// <param name="Percent">How much of the file is done, or null.</param>
/// <param name="Bitrate">The measured bitrate, or null.</param>
public sealed partial record LinkTranscodeState(string Video, string Audio, float? Framerate, double? Percent, int? Bitrate)
{
    /// <summary>The header a segment carries it in.</summary>
    public const string Header = "X-Zooid-Transcode";

    private const string Copy = "copy";

    private static readonly Dictionary<string, string> Codecs = new(StringComparer.Ordinal)
    {
        ["libx264"] = "h264",
        ["libx265"] = "hevc",
        ["libsvtav1"] = "av1",
        ["libfdk_aac"] = "aac",
        ["aac_at"] = "aac",
        ["libmp3lame"] = "mp3",
        ["libopus"] = "opus"
    };

    /// <summary>Gets a value indicating whether the video is sent as it is.</summary>
    public bool CopiesVideo => Video == Copy;

    /// <summary>Reads the state of a transcode this server runs.</summary>
    /// <param name="job">Jellyfin's transcode, or null.</param>
    /// <returns>The state, or null when nothing can be told.</returns>
    public static LinkTranscodeState? Of(TranscodingJob? job)
    {
        string? command;
        try
        {
            command = job?.Process?.StartInfo.Arguments;
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        return string.IsNullOrEmpty(command)
            ? null
            : new LinkTranscodeState(VideoEncoder().Match(command).Groups[1].Value, AudioEncoder().Match(command).Groups[1].Value, job!.Framerate, job.CompletionPercentage, job.BitRate);
    }

    /// <summary>Reads the header of a source.</summary>
    /// <param name="value">The header's value, or null.</param>
    /// <returns>The state, or null when it is missing or not one.</returns>
    public static LinkTranscodeState? Parse(string? value)
    {
        if (value is null || Shape().Match(value) is not { Success: true } match)
        {
            return null;
        }

        return new LinkTranscodeState(
            match.Groups[1].Value,
            match.Groups[2].Value,
            float.TryParse(match.Groups[3].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rate) ? rate : null,
            double.TryParse(match.Groups[4].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var percent) ? Math.Min(percent, 100) : null,
            int.TryParse(match.Groups[5].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var bitrate) ? bitrate : null);
    }

    /// <summary>Writes the state as the header's value.</summary>
    /// <returns>The value.</returns>
    public string Write()
        => string.Create(CultureInfo.InvariantCulture, $"{Video};{Audio};{Framerate:0.#};{Percent:0.#};{Bitrate}");

    /// <summary>Puts what ffmpeg does in place of what the player asked for.</summary>
    /// <param name="asked">What the player asked for.</param>
    /// <param name="video">The file's video track, or null when it is not known.</param>
    /// <param name="audio">The file's audio track that plays, or null when it is not known.</param>
    /// <returns>What the dashboard shows.</returns>
    public TranscodingInfo Over(TranscodingInfo asked, MediaStream? video, MediaStream? audio)
    {
        ArgumentNullException.ThrowIfNull(asked);
        var (videoCopied, audioCopied) = (Video == Copy, Audio == Copy);
        return new TranscodingInfo
        {
            VideoCodec = Codec(Video, video, asked.VideoCodec),
            AudioCodec = Codec(Audio, audio, asked.AudioCodec),
            Container = asked.Container,
            IsVideoDirect = videoCopied,
            IsAudioDirect = audioCopied,
            Bitrate = Bitrate ?? asked.Bitrate,
            Framerate = Framerate ?? asked.Framerate,
            CompletionPercentage = Percent ?? asked.CompletionPercentage,
            Width = videoCopied ? video?.Width ?? asked.Width : asked.Width,
            Height = videoCopied ? video?.Height ?? asked.Height : asked.Height,
            AudioChannels = audioCopied ? audio?.Channels ?? asked.AudioChannels : asked.AudioChannels,
            HardwareAccelerationType = Enum.TryParse<HardwareAccelerationType>(Video[(Video.LastIndexOf('_') + 1)..], true, out var hardware) && Video.Contains('_', StringComparison.Ordinal) ? hardware : HardwareAccelerationType.none,
            TranscodeReasons = asked.TranscodeReasons
        };
    }

    /// <summary>
    /// What a player asked for, as the dashboard shows a transcode. The first codec named is the one Jellyfin picks to encode, and a
    /// size is a limit the file's own may be under.
    /// </summary>
    /// <param name="query">The query of the player's request.</param>
    /// <param name="video">The file's video track, or null when it is not known.</param>
    /// <param name="audio">The file's audio track that plays, or null when it is not known.</param>
    /// <param name="triedDirect">Whether the player tried to play the file directly just before.</param>
    /// <returns>What the dashboard shows until the source tells more.</returns>
    public static TranscodingInfo Asked(IQueryCollection query, MediaStream? video, MediaStream? audio, bool triedDirect)
    {
        ArgumentNullException.ThrowIfNull(query);
        int? videoRate = Number("VideoBitrate"), audioRate = Number("AudioBitrate");
        var (width, height) = Fit(video, Number("MaxWidth") ?? Number("Width"), Number("MaxHeight") ?? Number("Height"));
        var channels = Number("TranscodingMaxAudioChannels");
        return new TranscodingInfo
        {
            VideoCodec = First("VideoCodec"),
            AudioCodec = First("AudioCodec"),
            Container = First("SegmentContainer"),
            Bitrate = videoRate is null && audioRate is null ? null : (int)Math.Min((long)(videoRate ?? 0) + (audioRate ?? 0), int.MaxValue),
            Width = width,
            Height = height,
            AudioChannels = audio?.Channels is > 0 and { } own ? Math.Min(channels ?? own, own) : channels,
            TranscodeReasons = Reasons(query["TranscodeReasons"].ToString(), triedDirect)
        };

        string? First(string name) => query[name].ToString().Split(',')[0] is { Length: > 0 } value ? value : null;
        int? Number(string name) => int.TryParse(query[name].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    /// <summary>
    /// Why a play is transcoded. Jellyfin says direct play failed whenever it has no better reason, even beside a better one, as when
    /// a viewer picks a lower quality. It is kept only when it is the one reason and the player did try.
    /// </summary>
    /// <param name="value">The reasons as they stand in a request.</param>
    /// <param name="triedDirect">Whether the player tried to play the file directly just before.</param>
    /// <returns>The reasons that are true.</returns>
    public static TranscodeReason Reasons(string? value, bool triedDirect)
    {
        if (!Enum.TryParse<TranscodeReason>(value, true, out var reasons))
        {
            return default;
        }

        return reasons == TranscodeReason.DirectPlayError && triedDirect ? reasons : reasons & ~TranscodeReason.DirectPlayError;
    }

    private static string? Codec(string encoder, MediaStream? track, string? asked)
    {
        if (encoder.Length == 0 || encoder == Copy)
        {
            return encoder.Length > 0 && track?.Codec is { Length: > 0 } own ? own : asked;
        }

        return Codecs.TryGetValue(encoder, out var codec) ? codec : encoder.Split('_')[0];
    }

    private static (int? Width, int? Height) Fit(MediaStream? video, int? width, int? height)
    {
        if (video is not { Width: > 0 and { } ownWidth, Height: > 0 and { } ownHeight })
        {
            return (width, height);
        }

        var scale = new[] { 1d, (width ?? ownWidth) / (double)ownWidth, (height ?? ownHeight) / (double)ownHeight }.Min();
        return ((int)(ownWidth * scale / 2) * 2, (int)(ownHeight * scale / 2) * 2);
    }

    [GeneratedRegex(@"-codec:v:0 ([a-z0-9_]{1,32})(?:\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex VideoEncoder();

    [GeneratedRegex(@"-codec:a:0 ([a-z0-9_]{1,32})(?:\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex AudioEncoder();

    [GeneratedRegex(@"^([a-z0-9_]{0,32});([a-z0-9_]{0,32});([0-9.]{0,12});([0-9.]{0,12});([0-9]{0,10})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();
}
