using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Siphonophore.Stolon;

namespace Jellyfin.Plugin.Zooid.Services.Usage;

/// <summary>
/// Logs what the server uses, with Zooid's part beside it, and gives unused memory back once the server has been idle for a while.
/// </summary>
[PluginService(ServiceLifetime.Singleton)]
public sealed class UsageMonitor : StolonWorker
{
    /// <summary>How often the usage is read.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    /// <summary>How often it is logged.</summary>
    public static readonly TimeSpan LogEvery = TimeSpan.FromMinutes(10);

    /// <summary>How long the server is idle before memory is given back, and the least time between two tries.</summary>
    public static readonly TimeSpan IdleFor = TimeSpan.FromMinutes(5);

    /// <summary>The wait after a try that gave little back.</summary>
    public static readonly TimeSpan AfterLittle = TimeSpan.FromHours(1);

    /// <summary>The growth that is logged at once, in bytes.</summary>
    public const long Jump = 256L * 1024 * 1024;

    /// <summary>The growth since the last try that makes another worth its pause, in bytes.</summary>
    public const long Worth = 128L * 1024 * 1024;

    private readonly Func<UsageSample> _read;
    private readonly Action _giveBack;
    private readonly ILogger<UsageMonitor> _logger;
    private UsageSample? _logged;
    private DateTime? _idleSince;
    private DateTime _nextTry = DateTime.MinValue;
    private long _floor;

    /// <summary>
    /// Initializes a new instance of the <see cref="UsageMonitor"/> class.
    /// </summary>
    /// <param name="reader">Reads the usage.</param>
    /// <param name="logger">Writes log entries.</param>
    public UsageMonitor(UsageReader reader, ILogger<UsageMonitor> logger)
        : this((reader ?? throw new ArgumentNullException(nameof(reader))).Read, FreeMemory.GiveBack, logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="UsageMonitor"/> class with its own reader, for tests.
    /// </summary>
    /// <param name="read">Reads the usage.</param>
    /// <param name="giveBack">Gives unused memory back.</param>
    /// <param name="logger">Writes log entries.</param>
    public UsageMonitor(Func<UsageSample> read, Action giveBack, ILogger<UsageMonitor> logger)
        : base(logger)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(giveBack);
        _read = read;
        _giveBack = giveBack;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override TimeSpan? Interval => Every;

    /// <summary>Reads the usage once, logs it when due, and gives memory back when the server is idle.</summary>
    public void Look()
    {
        var now = _read();
        if (_logged is not { } last || now.At - last.At >= LogEvery || now.Memory - last.Memory >= Jump)
        {
            Log(now, _logged);
            _logged = now;
        }

        _idleSince = now.IsIdle ? _idleSince ?? now.At : null;
        _floor = Math.Min(_floor, now.Memory);
        if (_idleSince is not { } since || now.At - since < IdleFor || now.At < _nextTry || now.Memory - _floor < Worth)
        {
            return;
        }

        var started = Stopwatch.GetTimestamp();
        _giveBack();
        var took = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var after = _read();
        var freed = Math.Max(0, now.Memory - after.Memory);
        _floor = after.Memory;
        _nextTry = now.At + (freed < now.Memory / 20 ? AfterLittle : IdleFor);
        _logger.LogInformation("Zooid usage: idle, {Freed} given back, Jellyfin at {Memory} ({Ms} ms)", FormatUtilities.FormatBytes(freed), FormatUtilities.FormatBytes(after.Memory), took);
    }

    /// <inheritdoc />
    protected override Task RunOnceAsync(CancellationToken cancellationToken)
    {
        Look();
        return Task.CompletedTask;
    }

    private void Log(UsageSample now, UsageSample? last)
    {
        var minutes = last is null ? 0 : (now.At - last.At).TotalMinutes;
        var cpu = minutes > 0 ? (now.Cpu - last!.Cpu).TotalMinutes / minutes / Environment.ProcessorCount * 100 : 0;
        var rate = minutes > 0 ? (long)((now.Allocated - last!.Allocated) / minutes) : 0;
        _logger.LogInformation(
            "Zooid usage: Jellyfin {Memory} (.NET {Managed}), CPU {Cpu}%, {Threads} threads, {Rate}/min allocated, server {Used} of {Total}, {Playing} playing, {Ffmpegs} ffmpeg ({FfmpegMemory}), tasks: {Tasks}",
            FormatUtilities.FormatBytes(now.Memory),
            FormatUtilities.FormatBytes(now.Managed),
            cpu.ToString("0.#", CultureInfo.InvariantCulture),
            now.Threads,
            FormatUtilities.FormatBytes(rate),
            FormatUtilities.FormatBytes(now.ServerUsed),
            FormatUtilities.FormatBytes(now.ServerTotal),
            now.Playing,
            now.Ffmpegs,
            FormatUtilities.FormatBytes(now.FfmpegMemory),
            now.Tasks.Count == 0 ? "none" : FormatUtilities.SanitizeForLog(string.Join(", ", now.Tasks), 200));
        _logger.LogInformation(
            "Zooid usage: Zooid {In} requests in, {Out} out, holds {Held}",
            now.RequestsIn - (last?.RequestsIn ?? 0),
            now.RequestsOut - (last?.RequestsOut ?? 0),
            now.Held.Count == 0 ? "nothing" : string.Join(", ", now.Held.Select(held => $"{held.Value} {held.Key}")));
    }
}
