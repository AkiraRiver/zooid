using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.Zooid.Models.History;

/// <summary>
/// The History page's counts and matches.
/// </summary>
public class HistoryStatusResponse
{
    /// <summary>Gets or sets how many files are kept in step.</summary>
    public int Synced { get; set; }

    /// <summary>Gets or sets how many of them are watched.</summary>
    public int Watched { get; set; }

    /// <summary>Gets or sets how many of them have a resume position.</summary>
    public int InProgress { get; set; }

    /// <summary>Gets or sets how many matches failed their last sync.</summary>
    public int Errored { get; set; }

    /// <summary>Gets or sets when the last full sync ended, in UTC, or null.</summary>
    public DateTime? LastSyncTime { get; set; }

    /// <summary>Gets or sets the matches.</summary>
    public List<HistoryMatchDto> Matches { get; set; } = new();

    /// <summary>Gets or sets how many files were synced on each of the last 14 days, oldest first.</summary>
    public List<HistoryDay> Days { get; set; } = new();
}
