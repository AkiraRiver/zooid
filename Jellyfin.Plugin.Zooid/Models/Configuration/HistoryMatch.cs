namespace Jellyfin.Plugin.Zooid.Models.Configuration;

/// <summary>
/// Pairs a user a connection offers for history with the user on this server whose history follows it.
/// </summary>
public class HistoryMatch
{
    /// <summary>Gets or sets the user's ID on the connection.</summary>
    public string SourceUserId { get; set; } = string.Empty;

    /// <summary>Gets or sets the user's name on the connection, for display.</summary>
    public string SourceUserName { get; set; } = string.Empty;

    /// <summary>Gets or sets the user's ID on this server.</summary>
    public string LocalUserId { get; set; } = string.Empty;
}
