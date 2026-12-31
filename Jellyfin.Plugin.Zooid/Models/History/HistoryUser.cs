namespace Jellyfin.Plugin.Zooid.Models.History;

/// <summary>
/// A user a server offers for history.
/// </summary>
public class HistoryUser
{
    /// <summary>Gets or sets the user's ID on the server that offers them.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the user's name.</summary>
    public string Name { get; set; } = string.Empty;
}
