using System;

namespace Jellyfin.Plugin.Zooid.Models.History;

/// <summary>
/// A state one server asks another to give one of its files. It is written only while the file still holds the expected state.
/// </summary>
public class HistoryProposal
{
    /// <summary>Gets or sets the file's item ID on the server that is asked.</summary>
    public string ItemId { get; set; } = string.Empty;

    /// <summary>Gets or sets the state the asking server last read there.</summary>
    public HistoryState? Expected { get; set; }

    /// <summary>Gets or sets the state both servers should hold.</summary>
    public HistoryState? Proposed { get; set; }

    /// <summary>Gets or sets when the proposed state came about, in the asked server's clock, or null when that was not seen.</summary>
    public DateTime? ChangedAt { get; set; }
}
