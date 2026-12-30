namespace Jellyfin.Plugin.Zooid.Models.Peer;

/// <summary>What a speed test of a connection measured.</summary>
/// <param name="Status">200 when it measured, or the status that says why not.</param>
/// <param name="Message">What to tell the admin.</param>
/// <param name="LatencyMs">The middle time of one signed call there and back, in milliseconds.</param>
/// <param name="JitterMs">How much that time changes from one call to the next, in milliseconds.</param>
/// <param name="Mbps">The speed files arrive at, in megabits per second.</param>
public sealed record PeerSpeedResult(int Status, string Message, double LatencyMs = 0, double JitterMs = 0, double Mbps = 0);
