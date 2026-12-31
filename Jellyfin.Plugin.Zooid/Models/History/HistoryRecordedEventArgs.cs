using System;

namespace Jellyfin.Plugin.Zooid.Models.History;

/// <summary>
/// Says that a change to a user's history was recorded.
/// </summary>
public sealed class HistoryRecordedEventArgs : EventArgs
{
    /// <summary>
    /// Initializes a new instance of the <see cref="HistoryRecordedEventArgs"/> class.
    /// </summary>
    /// <param name="userId">The user on this server.</param>
    /// <param name="origin">The entry key of the connection the change came from, or null for one made here.</param>
    public HistoryRecordedEventArgs(Guid userId, string? origin)
    {
        UserId = userId;
        Origin = origin;
    }

    /// <summary>Gets the user on this server.</summary>
    public Guid UserId { get; }

    /// <summary>Gets the entry key of the connection the change came from, or null for one made here.</summary>
    public string? Origin { get; }
}
