using System;

namespace Jellyfin.Plugin.Zooid.Models.History;

/// <summary>
/// Names one match in the history tables.
/// </summary>
/// <param name="ServerKey">The connection's entry key.</param>
/// <param name="SourceUserId">The user on the connection.</param>
/// <param name="LocalUserId">The user on this server.</param>
public readonly record struct HistoryKey(string ServerKey, Guid SourceUserId, Guid LocalUserId);
