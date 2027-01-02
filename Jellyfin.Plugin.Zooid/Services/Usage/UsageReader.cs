using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Zooid.Services.Connections;
using Jellyfin.Plugin.Zooid.Services.Files;
using Jellyfin.Plugin.Zooid.Services.Links;
using Jellyfin.Plugin.Zooid.Services.Queue;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Siphonophore.Stolon;

namespace Jellyfin.Plugin.Zooid.Services.Usage;

/// <summary>Reads what the Jellyfin process uses and what Zooid holds in it.</summary>
[PluginService(ServiceLifetime.Singleton)]
public sealed class UsageReader
{
    private readonly ISessionManager _sessions;
    private readonly ITaskManager _tasks;
    private readonly LinkSessions _streams;
    private readonly LinkTranscoder _transcoder;
    private readonly LinkGrants _grants;
    private readonly ILinkRegistry _links;
    private readonly LinkProbe _probe;
    private readonly LinkCacheFiller _filler;
    private readonly PieceHasher _hasher;
    private readonly LocalChangeObserver _changes;
    private readonly NonceCache _nonces;
    private readonly RequestSigner _signer;

    /// <summary>
    /// Initializes a new instance of the <see cref="UsageReader"/> class.
    /// </summary>
    /// <param name="sessions">Jellyfin's sessions.</param>
    /// <param name="tasks">Jellyfin's scheduled tasks.</param>
    /// <param name="streams">The links streamed from here.</param>
    /// <param name="transcoder">The plays other servers transcode.</param>
    /// <param name="grants">The plays allowed here.</param>
    /// <param name="links">The links in memory.</param>
    /// <param name="probe">The links that wait for media info.</param>
    /// <param name="filler">The files that wait for the link cache.</param>
    /// <param name="hasher">The files that wait to be hashed.</param>
    /// <param name="changes">The changes that wait to be sent.</param>
    /// <param name="nonces">The signed requests taken.</param>
    /// <param name="signer">The signed requests sent.</param>
    public UsageReader(
        ISessionManager sessions,
        ITaskManager tasks,
        LinkSessions streams,
        LinkTranscoder transcoder,
        LinkGrants grants,
        ILinkRegistry links,
        LinkProbe probe,
        LinkCacheFiller filler,
        PieceHasher hasher,
        LocalChangeObserver changes,
        NonceCache nonces,
        RequestSigner signer)
    {
        _sessions = sessions;
        _tasks = tasks;
        _streams = streams;
        _transcoder = transcoder;
        _grants = grants;
        _links = links;
        _probe = probe;
        _filler = filler;
        _hasher = hasher;
        _changes = changes;
        _nonces = nonces;
        _signer = signer;
    }

    /// <summary>Reads the machine's memory from what Linux says of it.</summary>
    /// <param name="lines">The lines of <c>/proc/meminfo</c>.</param>
    /// <returns>The bytes in use without the file cache, and the total. Both are 0 when a line is missing.</returns>
    public static (long Used, long Total) ServerMemory(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        long? total = null;
        long? free = null;
        foreach (var line in lines)
        {
            total ??= ValueOf(line, "MemTotal:");
            free ??= ValueOf(line, "MemAvailable:");
        }

        return total is { } all && free is { } available ? (all - available, all) : (0, 0);
    }

    /// <summary>Reads the usage now.</summary>
    /// <returns>The sample.</returns>
    public UsageSample Read()
    {
        using var process = Process.GetCurrentProcess();
        var (used, total) = ReadServerMemory();
        var (ffmpegs, ffmpegMemory) = ReadFfmpeg();
        return new UsageSample(
            DateTime.UtcNow,
            process.WorkingSet64,
            GC.GetTotalMemory(false),
            GC.GetTotalAllocatedBytes(),
            process.TotalProcessorTime,
            process.Threads.Count,
            used,
            total,
            _sessions.Sessions.Count(session => session.NowPlayingItem is not null),
            ffmpegs,
            ffmpegMemory,
            _tasks.ScheduledTasks.Where(task => task.State != TaskState.Idle).Select(task => task.Name).ToList(),
            _nonces.Taken,
            _signer.Signed,
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["streams"] = _streams.Count(),
                ["transcodes"] = _transcoder.Remembered,
                ["plays"] = _grants.Count(),
                ["links"] = (_links as TableLinkRegistry)?.Loaded ?? 0,
                ["nonces"] = _nonces.Count,
                ["probes waiting"] = _probe.Waiting,
                ["downloads waiting"] = _filler.Waiting,
                ["hashes waiting"] = _hasher.Waiting,
                ["changes waiting"] = _changes.PendingCount
            }.Where(held => held.Value > 0).ToList());
    }

    private static long? ValueOf(string line, string name)
        => line.StartsWith(name, StringComparison.Ordinal)
            && line[name.Length..].Trim().Split(' ') is [var kilobytes, ..]
            && long.TryParse(kilobytes, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                ? value * 1024
                : null;

    private static (long Used, long Total) ReadServerMemory()
    {
        try
        {
            return OperatingSystem.IsLinux() ? ServerMemory(File.ReadLines("/proc/meminfo")) : (0, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (0, 0);
        }
    }

    private static (int Count, long Memory) ReadFfmpeg()
    {
        var count = 0;
        var memory = 0L;
        foreach (var process in Process.GetProcessesByName("ffmpeg"))
        {
            using (process)
            {
                // One that ended since it was listed is not counted.
                try
                {
                    memory += process.WorkingSet64;
                    count++;
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    continue;
                }
            }
        }

        return (count, memory);
    }
}
