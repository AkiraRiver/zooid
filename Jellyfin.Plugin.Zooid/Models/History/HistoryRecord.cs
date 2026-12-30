using System;

namespace Jellyfin.Plugin.Zooid.Models.History;

/// <summary>
/// The state two servers last agreed on for one file of one match.
/// </summary>
/// <param name="Key">The match.</param>
/// <param name="SourceItemId">The file on the connection.</param>
/// <param name="LocalItemId">The file on this server.</param>
/// <param name="Name">The file's title, for display.</param>
/// <param name="State">The agreed state.</param>
/// <param name="SyncedAt">When the two agreed, in UTC.</param>
public sealed record HistoryRecord(HistoryKey Key, Guid SourceItemId, Guid LocalItemId, string Name, HistoryState State, DateTime SyncedAt);
