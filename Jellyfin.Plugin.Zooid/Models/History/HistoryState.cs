using System;

namespace Jellyfin.Plugin.Zooid.Models.History;

/// <summary>
/// What one user has done with one file: watched or not, how often, where they stopped, and when.
/// </summary>
/// <param name="Played">Whether the file is marked as watched.</param>
/// <param name="PlayCount">How many times it was played.</param>
/// <param name="PositionTicks">The resume position in ticks, or 0 for none.</param>
/// <param name="LastPlayed">When it was last played, in UTC, or null.</param>
/// <param name="Favorite">Whether it is a favorite, or null when favorites are not synced.</param>
public sealed record HistoryState(bool Played, int PlayCount, long PositionTicks, DateTime? LastPlayed, bool? Favorite)
{
    /// <summary>The state of a file nobody touched.</summary>
    public static readonly HistoryState Untouched = new(false, 0, 0, null, null);
}
