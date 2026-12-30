namespace Jellyfin.Plugin.Zooid.Models.Peer;

/// <summary>The playlist of a transcode the source runs for a link.</summary>
public class PeerTranscodePlaylist
{
    /// <summary>Gets or sets the HLS playlist, in which each segment carries only its own start and length.</summary>
    public string Playlist { get; set; } = string.Empty;
}
