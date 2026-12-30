namespace Jellyfin.Plugin.Zooid.Models.History;

/// <summary>
/// How many files were synced on one day.
/// </summary>
/// <param name="Updated">The count.</param>
public sealed record HistoryDay(int Updated);
