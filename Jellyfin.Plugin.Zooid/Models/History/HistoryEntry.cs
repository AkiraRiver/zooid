using System;

namespace Jellyfin.Plugin.Zooid.Models.History;

/// <summary>
/// One file of an offered user's history, as the server that offers the user answers it.
/// </summary>
public class HistoryEntry
{
    /// <summary>Gets or sets the file's item ID on the answering server.</summary>
    public string ItemId { get; set; } = string.Empty;

    /// <summary>Gets or sets the file's path on the answering server, with a link given as the file it stands in for.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Gets or sets the user's state for the file.</summary>
    public HistoryState State { get; set; } = HistoryState.Untouched;

    /// <summary>Gets or sets when the state changed, in the answering server's clock, or null when that was not seen.</summary>
    public DateTime? ChangedAt { get; set; }
}
