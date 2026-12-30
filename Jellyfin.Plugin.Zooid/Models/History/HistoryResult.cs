namespace Jellyfin.Plugin.Zooid.Models.History;

/// <summary>
/// The answer to one proposed state.
/// </summary>
public class HistoryResult
{
    /// <summary>Gets or sets the file's item ID on the answering server.</summary>
    public string ItemId { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the file holds the proposed state.</summary>
    public bool Applied { get; set; }

    /// <summary>Gets or sets what the file holds when it changed since it was read, or null when the file cannot be written.</summary>
    public HistoryEntry? Current { get; set; }
}
