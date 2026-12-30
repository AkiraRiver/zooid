using System;

namespace Jellyfin.Plugin.Zooid.Models.History;

/// <summary>
/// One synced file as the History page lists it.
/// </summary>
public class HistoryItemDto
{
    /// <summary>Gets or sets the file's item ID on this server.</summary>
    public string ItemId { get; set; } = string.Empty;

    /// <summary>Gets or sets the file's title.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the name of the user on this server.</summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>Gets or sets the name of the user on the connection.</summary>
    public string SourceUserName { get; set; } = string.Empty;

    /// <summary>Gets or sets the connection's name.</summary>
    public string ServerName { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the file is marked as watched.</summary>
    public bool Played { get; set; }

    /// <summary>Gets or sets how many times it was played.</summary>
    public int PlayCount { get; set; }

    /// <summary>Gets or sets the resume position in ticks.</summary>
    public long PositionTicks { get; set; }

    /// <summary>Gets or sets when it was last played, in UTC, or null.</summary>
    public DateTime? LastPlayed { get; set; }

    /// <summary>Gets or sets whether it is a favorite, or null when favorites are not synced.</summary>
    public bool? Favorite { get; set; }

    /// <summary>Gets or sets when the two servers last agreed on it, in UTC.</summary>
    public DateTime SyncedAt { get; set; }
}
