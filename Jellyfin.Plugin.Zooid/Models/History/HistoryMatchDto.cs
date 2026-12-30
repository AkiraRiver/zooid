namespace Jellyfin.Plugin.Zooid.Models.History;

/// <summary>
/// One match as the History page shows it.
/// </summary>
public class HistoryMatchDto
{
    /// <summary>Gets or sets the connection's server ID.</summary>
    public string ServerId { get; set; } = string.Empty;

    /// <summary>Gets or sets the connection's name.</summary>
    public string ServerName { get; set; } = string.Empty;

    /// <summary>Gets or sets the name of the user on the connection.</summary>
    public string SourceUserName { get; set; } = string.Empty;

    /// <summary>Gets or sets the name of the user on this server.</summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>Gets or sets why the last sync failed, or null when it went through.</summary>
    public string? Problem { get; set; }
}
