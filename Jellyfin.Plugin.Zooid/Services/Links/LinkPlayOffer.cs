using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Zooid.Services.Links;

/// <summary>
/// Tells a player how to play a link its source transcodes, when Jellyfin would not. Jellyfin answers by what the user may do on
/// this server, and leaves a user who may not transcode here with no way to play, though the transcode runs on the source.
/// </summary>
public sealed class LinkPlayOffer
{
    private const string DeviceIdClaim = "Jellyfin-DeviceId";
    private const string TokenClaim = "Jellyfin-Token";

    private readonly IDictionary<string, object?> _asked;
    private readonly object? _posted;
    private readonly Guid _itemId;
    private readonly User _user;

    private LinkPlayOffer(IDictionary<string, object?> asked, Guid itemId, User user)
    {
        _asked = asked;
        _asked.TryGetValue("playbackInfoDto", out _posted);
        _itemId = itemId;
        _user = user;
    }

    /// <summary>Keeps what a player asked, when its user may not transcode video here.</summary>
    /// <param name="asked">The arguments of Jellyfin's playback info action.</param>
    /// <param name="itemId">The item asked for.</param>
    /// <param name="user">The user playing it, or null.</param>
    /// <returns>The offer to make once Jellyfin has answered, or null when Jellyfin's own answer will do.</returns>
    public static LinkPlayOffer? For(IDictionary<string, object?> asked, Guid itemId, User? user)
    {
        ArgumentNullException.ThrowIfNull(asked);
        return user is null || user.HasPermission(PermissionKind.EnableVideoPlaybackTranscoding)
            ? null
            : new LinkPlayOffer(new Dictionary<string, object?>(asked, StringComparer.OrdinalIgnoreCase), itemId, user);
    }

    /// <summary>
    /// Writes the address of the source's transcode into a media source, by the same rules Jellyfin writes its own. A media source
    /// that plays directly is left as it is, and so is any request that turned transcoding off.
    /// </summary>
    /// <param name="source">The link's media source, as Jellyfin answered it.</param>
    /// <param name="playSessionId">The play session Jellyfin gave.</param>
    /// <param name="http">The request.</param>
    /// <param name="services">Finds Jellyfin's own services.</param>
    /// <param name="logger">Writes log entries.</param>
    /// <returns><c>true</c> when the address was written.</returns>
    public bool Apply(MediaSourceInfo source, string? playSessionId, HttpContext http, IServiceProvider services, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(services);
        var deviceId = http.User.FindFirstValue(DeviceIdClaim);
        var token = http.User.FindFirstValue(TokenClaim);
        if (source.SupportsDirectPlay
            || Asked<bool>("EnableTranscoding") == false
            || string.IsNullOrEmpty(playSessionId)
            || (Posted<DeviceProfile>("DeviceProfile") ?? services.GetService<IDeviceManager>()?.GetCapabilities(deviceId)?.DeviceProfile) is not { } profile
            || services.GetService<IMediaEncoder>() is not { } encoder)
        {
            return false;
        }

        var copyVideo = Asked<bool>("AllowVideoStreamCopy") ?? true;
        var copyAudio = Asked<bool>("AllowAudioStreamCopy") ?? true;
        var options = new MediaOptions
        {
            MediaSources = new[] { source },
            Context = EncodingContext.Streaming,
            DeviceId = deviceId,
            ItemId = _itemId,
            Profile = profile,
            MaxAudioChannels = Asked<int>("MaxAudioChannels"),
            MaxBitrate = MaxBitrate(Asked<int>("MaxStreamingBitrate") ?? profile.MaxStreamingBitrate, http, services),
            AllowVideoStreamCopy = copyVideo,
            AllowAudioStreamCopy = copyAudio,
            AlwaysBurnInSubtitleWhenTranscoding = Asked<bool>("AlwaysBurnInSubtitleWhenTranscoding") ?? false,
            EnableDirectPlay = false,
            EnableDirectStream = false
        };

        // The tracks picked are those of one version.
        if (string.Equals(Text("MediaSourceId"), source.Id, StringComparison.OrdinalIgnoreCase))
        {
            options.MediaSourceId = source.Id;
            options.AudioStreamIndex = Asked<int>("AudioStreamIndex");
            options.SubtitleStreamIndex = Asked<int>("SubtitleStreamIndex");
        }

        var (transcoding, direct) = (source.SupportsTranscoding, source.SupportsDirectStream);
        (source.SupportsTranscoding, source.SupportsDirectStream) = (true, true);
        var info = new StreamBuilder(encoder, logger).GetOptimalVideoStream(options);

        // Only an HLS transcode is handed to the source.
        if (info is not { SubProtocol: MediaStreamProtocol.hls })
        {
            (source.SupportsTranscoding, source.SupportsDirectStream) = (transcoding, direct);
            return false;
        }

        info.PlaySessionId = playSessionId;
        info.StartPositionTicks = Asked<long>("StartTimeTicks") ?? 0;
        info.PlayMethod = PlayMethod.Transcode;
        source.SupportsDirectStream = false;
        source.TranscodingUrl = info.ToUrl(null, token, null)
            + (copyVideo ? string.Empty : "&allowVideoStreamCopy=false")
            + (copyAudio ? string.Empty : "&allowAudioStreamCopy=false")
            + (info.AlwaysBurnInSubtitleWhenTranscoding ? "&alwaysBurnInSubtitleWhenTranscoding=true" : string.Empty);
        source.TranscodingContainer = info.Container;
        source.TranscodingSubProtocol = info.SubProtocol;
        source.TranscodeReasons = info.TranscodeReasons;
        source.DefaultAudioStreamIndex = info.AudioStreamIndex;
        source.DefaultSubtitleStreamIndex = info.SubtitleStreamIndex;
        foreach (var subtitle in info.GetSubtitleProfiles(encoder, false, "-", token))
        {
            foreach (var stream in source.MediaStreams.Where(s => s.Type == MediaStreamType.Subtitle && s.Index == subtitle.Index))
            {
                stream.DeliveryMethod = subtitle.DeliveryMethod;
                if (subtitle.DeliveryMethod == SubtitleDeliveryMethod.External)
                {
                    (stream.DeliveryUrl, stream.IsExternalUrl) = (subtitle.Url?.TrimStart('-'), subtitle.IsExternalUrl);
                }
            }
        }

        return true;
    }

    /// <summary>The bitrate asked for, held to the limit for players outside the local network, as Jellyfin does.</summary>
    private int? MaxBitrate(int? asked, HttpContext http, IServiceProvider services)
    {
        var limit = _user.RemoteClientBitrateLimit is > 0 and { } own ? own : services.GetService<IServerConfigurationManager>()?.Configuration.RemoteClientBitrateLimit ?? 0;
        return limit > 0 && services.GetService<INetworkManager>()?.IsInLocalNetwork(http.GetNormalizedRemoteIP()) != true
            ? Math.Min(asked ?? limit, limit)
            : asked;
    }

    /// <summary>A value from the query, or from the body when the query has none. Jellyfin's body type is not one a plugin can name.</summary>
    private T? Asked<T>(string name)
        where T : struct
        => _asked.TryGetValue(name, out var value) && value is T given ? given : _posted?.GetType().GetProperty(name)?.GetValue(_posted) as T?;

    private string? Text(string name)
        => _asked.TryGetValue(name, out var value) && value is string { Length: > 0 } given ? given : Posted<string>(name);

    private T? Posted<T>(string name)
        where T : class
        => _posted?.GetType().GetProperty(name)?.GetValue(_posted) as T;
}
