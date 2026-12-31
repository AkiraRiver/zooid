using System;
using System.Collections.Generic;
using System.Security.Claims;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Zooid.Services.Links;
using Jellyfin.Plugin.Zooid.Tests.Fakes;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Zooid.Tests.Services.Links;

/// <summary>
/// A user who may not transcode here is told how to play what the source transcodes, and nobody else's answer is touched.
/// </summary>
public class LinkPlayOfferTests
{
    private static readonly Guid Item = Guid.Parse("33333333333333333333333333333333");

    /// <summary>
    /// Only a user who may not transcode here needs an offer.
    /// True: every other user gets Jellyfin's own answer, unchanged.
    /// False: this plugin would rewrite answers that were right.
    /// </summary>
    [Fact]
    public void For_UserWhoMayTranscode_IsNone()
    {
        Assert.Null(LinkPlayOffer.For(new Dictionary<string, object?>(), Item, Viewer(true)));
        Assert.Null(LinkPlayOffer.For(new Dictionary<string, object?>(), Item, null));
        Assert.NotNull(LinkPlayOffer.For(new Dictionary<string, object?>(), Item, Viewer(false)));
    }

    /// <summary>
    /// The offer names the transcode the player can play, unless it plays the file directly or turned transcoding off.
    /// True: the player asks for HLS, which the source then makes.
    /// False: the player would be told nothing can play, or be sent to a transcode it does not need.
    /// </summary>
    /// <param name="direct">Whether the player can play the file as it is.</param>
    /// <param name="enabled">What the request says of transcoding, or null for nothing.</param>
    /// <param name="offered">Whether the address is written.</param>
    [Theory]
    [InlineData(false, null, true)]
    [InlineData(true, null, false)]
    [InlineData(false, false, false)]
    public void Apply_WritesTheTranscode(bool direct, bool? enabled, bool offered)
    {
        var (encoder, encoderStub) = InterfaceStub.Create<IMediaEncoder>();
        encoderStub.Answer("CanEncodeToAudioCodec", _ => true);
        using var services = new ServiceCollection().AddSingleton(encoder).BuildServiceProvider();
        var profile = new DeviceProfile
        {
            TranscodingProfiles = new[] { new TranscodingProfile { Container = "ts", Type = DlnaProfileType.Video, VideoCodec = "h264", AudioCodec = "aac", Protocol = MediaStreamProtocol.hls } }
        };
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("Jellyfin-DeviceId", "tv"), new Claim("Jellyfin-Token", "token") })) };
        var source = new MediaSourceInfo
        {
            Id = Item.ToString("N"),
            Container = "mkv",
            SupportsDirectPlay = direct,
            SupportsTranscoding = false,
            SupportsDirectStream = false,
            RunTimeTicks = TimeSpan.TicksPerHour,
            MediaStreams = new[] { new MediaStream { Index = 0, Type = MediaStreamType.Video, Codec = "hevc", Width = 1920, Height = 1080 }, new MediaStream { Index = 1, Type = MediaStreamType.Audio, Codec = "ac3", Channels = 6 } }
        };
        var asked = new Dictionary<string, object?> { ["enableTranscoding"] = enabled, ["startTimeTicks"] = 7L, ["playbackInfoDto"] = new { DeviceProfile = profile } };

        var written = LinkPlayOffer.For(asked, Item, Viewer(false))!.Apply(source, "play", http, services, NullLogger.Instance);

        Assert.Equal((offered, offered), (written, source.SupportsTranscoding));
        if (offered)
        {
            Assert.Contains("/master.m3u8?", source.TranscodingUrl, StringComparison.Ordinal);
            Assert.All(new[] { "VideoCodec=h264", "AudioCodec=aac", "PlaySessionId=play", "DeviceId=tv", "ApiKey=token" }, part => Assert.Contains(part, source.TranscodingUrl, StringComparison.Ordinal));
        }
        else
        {
            Assert.Null(source.TranscodingUrl);
        }
    }

    private static User Viewer(bool mayTranscode)
    {
        var user = new User("viewer", "Default", "Default");
        user.SetPermission(PermissionKind.EnableVideoPlaybackTranscoding, mayTranscode);
        return user;
    }
}
