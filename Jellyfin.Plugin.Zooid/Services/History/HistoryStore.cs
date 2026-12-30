using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.Zooid.Models.History;
using Jellyfin.Plugin.Zooid.Services.Database;
using Jellyfin.Plugin.Zooid.Services.Queue;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Siphonophore.Stolon;

#pragma warning disable CA2100 // SQL is internal and parameterized.

namespace Jellyfin.Plugin.Zooid.Services.History;

/// <summary>
/// Keeps what history sync needs to remember: when each synced user's files changed, what each match last agreed on, and how far each match has read.
/// </summary>
[PluginService(ServiceLifetime.Singleton)]
public sealed class HistoryStore : QueueStoreBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="HistoryStore"/> class.
    /// </summary>
    /// <param name="databaseProvider">Opens the sync database on first use.</param>
    /// <param name="logger">Writes log entries.</param>
    public HistoryStore(ISyncDatabaseProvider databaseProvider, ILogger<HistoryStore> logger)
        : base(databaseProvider, logger)
    {
    }

    /// <summary>Raised after a change is recorded, with the user and the entry key of the connection it came from, or null for a change made here.</summary>
    public event EventHandler<HistoryRecordedEventArgs>? Recorded;

    /// <summary>
    /// Records that a user's state for a file changed, as the newest change.
    /// </summary>
    /// <param name="userId">The user on this server.</param>
    /// <param name="itemId">The file on this server.</param>
    /// <param name="changedAt">When it changed, in UTC.</param>
    /// <param name="origin">The entry key of the connection the change came from, or null for a change made here.</param>
    public void Record(Guid userId, Guid itemId, DateTime changedAt, string? origin)
    {
        Write(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                DELETE FROM HistoryChanges WHERE UserId = @u AND ItemId = @i;
                INSERT INTO HistoryChanges (UserId, ItemId, ChangedAt, Origin) VALUES (@u, @i, @at, @o);";
            SqlValues.Add(cmd, "@u", Id(userId));
            SqlValues.Add(cmd, "@i", Id(itemId));
            SqlValues.Add(cmd, "@at", changedAt.Ticks);
            SqlValues.Add(cmd, "@o", origin ?? string.Empty);
            cmd.ExecuteNonQuery();
        });
        Recorded?.Invoke(this, new HistoryRecordedEventArgs(userId, origin));
    }

    /// <summary>
    /// Gets the number of the newest change, which only grows.
    /// </summary>
    /// <returns>The number, or 0 before the first change.</returns>
    public long LastChange() => Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT seq FROM sqlite_sequence WHERE name = 'HistoryChanges'";
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
    });

    /// <summary>
    /// Lists a user's changes after a point, oldest first, without those that came from one connection.
    /// </summary>
    /// <param name="userId">The user on this server.</param>
    /// <param name="since">The number of the last change already read.</param>
    /// <param name="notFrom">The entry key of the connection that reads them.</param>
    /// <param name="limit">The most changes to list.</param>
    /// <returns>Each change's number and file.</returns>
    public IReadOnlyList<(long Number, Guid ItemId)> ChangesSince(Guid userId, long since, string notFrom, int limit) => Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Number, ItemId FROM HistoryChanges WHERE UserId = @u AND Number > @s AND Origin <> @o ORDER BY Number LIMIT @l";
        SqlValues.Add(cmd, "@u", Id(userId));
        SqlValues.Add(cmd, "@s", since);
        SqlValues.Add(cmd, "@o", notFrom);
        SqlValues.Add(cmd, "@l", limit);
        var changes = new List<(long, Guid)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            changes.Add((reader.GetInt64(0), Guid.Parse(reader.GetString(1))));
        }

        return changes;
    });

    /// <summary>
    /// Gets when a user's state for a file last changed, as far as this server saw.
    /// </summary>
    /// <param name="userId">The user on this server.</param>
    /// <param name="itemId">The file on this server.</param>
    /// <returns>The time in UTC, or null.</returns>
    public DateTime? ChangedAt(Guid userId, Guid itemId) => Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ChangedAt FROM HistoryChanges WHERE UserId = @u AND ItemId = @i";
        SqlValues.Add(cmd, "@u", Id(userId));
        SqlValues.Add(cmd, "@i", Id(itemId));
        return cmd.ExecuteScalar() is long ticks ? new DateTime(ticks, DateTimeKind.Utc) : (DateTime?)null;
    });

    /// <summary>
    /// Gets how far a match has read each server's changes.
    /// </summary>
    /// <param name="key">The match.</param>
    /// <returns>The number of the last change read on the connection and here, or null before the first full sync.</returns>
    public (long Source, long Local)? Progress(HistoryKey key) => Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT SourceChange, LocalChange FROM HistoryProgress WHERE " + Match;
        AddKey(cmd, key);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? (reader.GetInt64(0), reader.GetInt64(1)) : ((long, long)?)null;
    });

    /// <summary>
    /// Saves how far a match has read each server's changes, or forgets it so the next sync reads everything.
    /// </summary>
    /// <param name="key">The match.</param>
    /// <param name="progress">The number of the last change read on the connection and here, or null.</param>
    public void SetProgress(HistoryKey key, (long Source, long Local)? progress) => Write(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = progress is null
            ? "DELETE FROM HistoryProgress WHERE " + Match
            : "INSERT OR REPLACE INTO HistoryProgress (ServerKey, SourceUserId, LocalUserId, SourceChange, LocalChange) VALUES (@k, @su, @lu, @sc, @lc)";
        AddKey(cmd, key);
        SqlValues.Add(cmd, "@sc", progress?.Source ?? 0);
        SqlValues.Add(cmd, "@lc", progress?.Local ?? 0);
        cmd.ExecuteNonQuery();
    });

    /// <summary>
    /// Finds what a match last agreed on for one file, by the file's ID on either server.
    /// </summary>
    /// <param name="key">The match.</param>
    /// <param name="itemId">The file's ID.</param>
    /// <param name="onSource">Whether the ID is the connection's rather than this server's.</param>
    /// <returns>The record, or null.</returns>
    public HistoryRecord? Find(HistoryKey key, Guid itemId, bool onSource) => Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM HistoryItems WHERE " + Match + (onSource ? " AND SourceItemId = @i" : " AND LocalItemId = @i") + " LIMIT 1";
        AddKey(cmd, key);
        SqlValues.Add(cmd, "@i", Id(itemId));
        return ReadRecords(cmd).FirstOrDefault();
    });

    /// <summary>
    /// Lists every file a match agreed on.
    /// </summary>
    /// <param name="key">The match.</param>
    /// <returns>The files on this server.</returns>
    public IReadOnlyList<Guid> LocalItems(HistoryKey key) => Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT LocalItemId FROM HistoryItems WHERE " + Match;
        AddKey(cmd, key);
        var items = new List<Guid>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            items.Add(Guid.Parse(reader.GetString(0)));
        }

        return items;
    });

    /// <summary>
    /// Saves what a match agreed on for one file.
    /// </summary>
    /// <param name="record">The agreement.</param>
    public void Save(HistoryRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        Write(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT OR REPLACE INTO HistoryItems (ServerKey, SourceUserId, LocalUserId, LocalItemId, SourceItemId, Name, Played, PlayCount, PositionTicks, LastPlayed, Favorite, SyncedAt)
                VALUES (@k, @su, @lu, @li, @si, @n, @p, @c, @t, @d, @f, @at)";
            AddKey(cmd, record.Key);
            SqlValues.Add(cmd, "@li", Id(record.LocalItemId));
            SqlValues.Add(cmd, "@si", Id(record.SourceItemId));
            SqlValues.Add(cmd, "@n", record.Name);
            SqlValues.Add(cmd, "@p", record.State.Played ? 1 : 0);
            SqlValues.Add(cmd, "@c", record.State.PlayCount);
            SqlValues.Add(cmd, "@t", record.State.PositionTicks);
            SqlValues.Add(cmd, "@d", record.State.LastPlayed?.Ticks);
            SqlValues.Add(cmd, "@f", record.State.Favorite is { } favorite ? (favorite ? 1 : 0) : null);
            SqlValues.Add(cmd, "@at", record.SyncedAt.Ticks);
            cmd.ExecuteNonQuery();
        });
    }

    /// <summary>
    /// Lists a page of agreed files, the newest first.
    /// </summary>
    /// <param name="search">Text to find in the titles, or null.</param>
    /// <param name="localUserId">The user on this server to list, or null for all.</param>
    /// <param name="skip">How many to pass over.</param>
    /// <param name="take">The most to list.</param>
    /// <returns>The files and how many there are in all.</returns>
    public (IReadOnlyList<HistoryRecord> Items, int Total) Page(string? search, Guid? localUserId, int skip, int take) => Read(conn =>
    {
        var where = " WHERE (@s = '' OR instr(lower(Name), lower(@s)) > 0) AND (@u = '' OR LocalUserId = @u)";
        using var count = conn.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM HistoryItems" + where;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM HistoryItems" + where + " ORDER BY SyncedAt DESC, Name, LocalItemId LIMIT @t OFFSET @o";
        foreach (var command in new[] { count, cmd })
        {
            SqlValues.Add(command, "@s", search?.Trim() ?? string.Empty);
            SqlValues.Add(command, "@u", localUserId is { } id ? Id(id) : string.Empty);
        }

        SqlValues.Add(cmd, "@t", take);
        SqlValues.Add(cmd, "@o", skip);
        return ((IReadOnlyList<HistoryRecord>)ReadRecords(cmd), Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture));
    });

    /// <summary>
    /// Counts the agreed files that are watched, in progress, and in all.
    /// </summary>
    /// <returns>The counts.</returns>
    public (int Watched, int InProgress, int Total) Counts() => Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(SUM(Played), 0), COALESCE(SUM(PositionTicks > 0), 0), COUNT(*) FROM HistoryItems";
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
    });

    /// <summary>
    /// Counts the files last synced on each of the last days.
    /// </summary>
    /// <param name="now">The time now, in UTC.</param>
    /// <param name="days">How many days to count, today included.</param>
    /// <returns>One count for each day, oldest first.</returns>
    public IReadOnlyList<int> Days(DateTime now, int days) => Read(conn =>
    {
        var first = now.Date.AddDays(1 - days).Ticks;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT (SyncedAt - @f) / @d, COUNT(*) FROM HistoryItems WHERE SyncedAt >= @f GROUP BY 1";
        SqlValues.Add(cmd, "@f", first);
        SqlValues.Add(cmd, "@d", TimeSpan.TicksPerDay);
        var counts = new int[days];
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            counts[Math.Clamp(reader.GetInt64(0), 0, days - 1)] += reader.GetInt32(1);
        }

        return (IReadOnlyList<int>)counts;
    });

    /// <summary>
    /// Forgets every match that is gone and the changes of every user no connection syncs.
    /// </summary>
    /// <param name="matches">The matches that remain.</param>
    /// <param name="users">The users on this server that are still synced with some connection.</param>
    public void Keep(IReadOnlyCollection<HistoryKey> matches, IReadOnlyCollection<Guid> users)
    {
        ArgumentNullException.ThrowIfNull(matches);
        ArgumentNullException.ThrowIfNull(users);
        Write(conn =>
        {
            foreach (var table in MatchTables)
            {
                foreach (var gone in Keys(conn, table).Where(k => !matches.Contains(k)))
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "DELETE FROM " + table + " WHERE " + Match;
                    AddKey(cmd, gone);
                    cmd.ExecuteNonQuery();
                }
            }

            foreach (var gone in Users(conn).Where(u => !users.Contains(u)))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM HistoryChanges WHERE UserId = @u";
                SqlValues.Add(cmd, "@u", Id(gone));
                cmd.ExecuteNonQuery();
            }
        });
    }

    /// <summary>
    /// Forgets every agreement and all progress, so the next sync compares everything again.
    /// </summary>
    /// <returns>How many files were forgotten.</returns>
    public int Clear() => Write(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM HistoryProgress";
        cmd.ExecuteNonQuery();
        using var items = conn.CreateCommand();
        items.CommandText = "DELETE FROM HistoryItems";
        return items.ExecuteNonQuery();
    });

    private static readonly string[] MatchTables = { "HistoryItems", "HistoryProgress" };

    private const string Match = "ServerKey = @k AND SourceUserId = @su AND LocalUserId = @lu";

    private static void AddKey(SqliteCommand cmd, HistoryKey key)
    {
        SqlValues.Add(cmd, "@k", key.ServerKey);
        SqlValues.Add(cmd, "@su", Id(key.SourceUserId));
        SqlValues.Add(cmd, "@lu", Id(key.LocalUserId));
    }

    private static string Id(Guid id) => id.ToString("N", CultureInfo.InvariantCulture);

    private static List<HistoryKey> Keys(SqliteConnection conn, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT ServerKey, SourceUserId, LocalUserId FROM " + table;
        var keys = new List<HistoryKey>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            keys.Add(new HistoryKey(reader.GetString(0), Guid.Parse(reader.GetString(1)), Guid.Parse(reader.GetString(2))));
        }

        return keys;
    }

    private static List<Guid> Users(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT UserId FROM HistoryChanges";
        var users = new List<Guid>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            users.Add(Guid.Parse(reader.GetString(0)));
        }

        return users;
    }

    private static List<HistoryRecord> ReadRecords(SqliteCommand cmd)
    {
        var records = new List<HistoryRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string Text(string column) => reader.GetString(reader.GetOrdinal(column));
            long? Number(string column) => reader.IsDBNull(reader.GetOrdinal(column)) ? null : reader.GetInt64(reader.GetOrdinal(column));
            var state = new HistoryState(
                Number("Played") == 1,
                (int)(Number("PlayCount") ?? 0),
                Number("PositionTicks") ?? 0,
                Number("LastPlayed") is { } played ? new DateTime(played, DateTimeKind.Utc) : null,
                Number("Favorite") is { } favorite ? favorite == 1 : null);
            records.Add(new HistoryRecord(
                new HistoryKey(Text("ServerKey"), Guid.Parse(Text("SourceUserId")), Guid.Parse(Text("LocalUserId"))),
                Guid.Parse(Text("SourceItemId")),
                Guid.Parse(Text("LocalItemId")),
                Text("Name"),
                state,
                new DateTime(Number("SyncedAt") ?? 0, DateTimeKind.Utc)));
        }

        return records;
    }
}
