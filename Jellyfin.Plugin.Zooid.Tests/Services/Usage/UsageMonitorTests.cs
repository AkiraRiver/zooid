using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Zooid.Services.Usage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Zooid.Tests.Services.Usage;

/// <summary>
/// The usage is logged at a steady pace, and memory is given back only on an idle server.
/// </summary>
public sealed class UsageMonitorTests : IDisposable
{
    private const long Megabyte = 1024 * 1024;

    private readonly Lines _lines = new();
    private readonly UsageMonitor _monitor;
    private UsageSample _now = Sample();
    private long _freed = 500 * Megabyte;
    private int _tries;

    /// <summary>
    /// Initializes a new instance of the <see cref="UsageMonitorTests"/> class.
    /// </summary>
    public UsageMonitorTests()
        => _monitor = new UsageMonitor(
            () => _now,
            () =>
            {
                _tries++;
                _now = _now with { Memory = _now.Memory - _freed };
            },
            _lines);

    /// <inheritdoc />
    public void Dispose() => _monitor.Dispose();

    /// <summary>
    /// The monitor refuses to be built without what it needs.
    /// True: the mistake is named at once.
    /// False: the first run would fail with an unrelated null reference.
    /// </summary>
    [Fact]
    public void Constructor_MissingParts_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new UsageMonitor(null!, NullLogger<UsageMonitor>.Instance));
        Assert.Throws<ArgumentNullException>(() => new UsageMonitor(null!, () => { }, NullLogger<UsageMonitor>.Instance));
        Assert.Throws<ArgumentNullException>(() => new UsageMonitor(() => _now, null!, NullLogger<UsageMonitor>.Instance));
    }

    /// <summary>
    /// The usage is logged at the start, every ten minutes, and at once when memory jumps.
    /// True: the log shows when memory began to climb, without a line a minute.
    /// False: a climb would be missed, or the log would fill.
    /// </summary>
    [Fact]
    public void Look_LogsEveryTenMinutesAndOnAJump()
    {
        _now = _now with { Playing = 1 };
        After(0);
        Assert.Equal(2, _lines.Count);

        After(9);
        Assert.Equal(2, _lines.Count);

        After(1);
        Assert.Equal(4, _lines.Count);

        _now = _now with { Memory = _now.Memory + UsageMonitor.Jump };
        After(1);
        Assert.Equal(6, _lines.Count);
    }

    /// <summary>
    /// A line gives the processor share, the memory handed out a minute, and Zooid's own part since the last line.
    /// True: a reader can tell Zooid's work from the rest of the server's.
    /// False: totals since the start would be read as what happens now.
    /// </summary>
    [Fact]
    public void Look_LogsTheChangeSinceTheLastLine()
    {
        _now = _now with { Playing = 1, RequestsIn = 100, RequestsOut = 50 };
        After(0);
        _now = _now with
        {
            Cpu = _now.Cpu + TimeSpan.FromMinutes(5 * Environment.ProcessorCount),
            Allocated = _now.Allocated + (100 * Megabyte),
            RequestsIn = 103,
            RequestsOut = 51,
            Tasks = new[] { "Scan\nlibrary" },
            Held = new KeyValuePair<string, int>[] { new("streams", 1), new("links", 20) }
        };
        After(10);

        Assert.Contains("CPU 50%", _lines[^2], StringComparison.Ordinal);
        Assert.Contains("10.00 MB/min", _lines[^2], StringComparison.Ordinal);
        Assert.DoesNotContain("\n", _lines[^2], StringComparison.Ordinal);
        Assert.EndsWith("Zooid 3 requests in, 1 out, holds 1 streams, 20 links", _lines[^1], StringComparison.Ordinal);
    }

    /// <summary>
    /// Memory is given back after five idle minutes, and again only once it has grown.
    /// True: an idle server's memory comes down, with no pause repeated for nothing.
    /// False: memory would stay high, or the server would pause each minute.
    /// </summary>
    [Fact]
    public void Look_IdleServer_GivesMemoryBackOnce()
    {
        After(0);
        After(4);
        Assert.Equal(0, _tries);

        After(1);
        Assert.Equal(1, _tries);
        Assert.Contains("500.00 MB given back", _lines[^1], StringComparison.Ordinal);

        After(30);
        Assert.Equal(1, _tries);

        _now = _now with { Memory = _now.Memory + UsageMonitor.Worth };
        After(1);
        Assert.Equal(2, _tries);
    }

    /// <summary>
    /// A try that gives little back is not repeated for an hour, even while memory climbs.
    /// True: memory something still uses does not make the server pause every few minutes.
    /// False: a leak in any plugin would also cost a pause each time.
    /// </summary>
    [Fact]
    public void Look_LittleGivenBack_WaitsAnHour()
    {
        _freed = 0;
        After(0);
        After(5);
        Assert.Equal(1, _tries);

        _now = _now with { Memory = _now.Memory * 2 };
        After(59);
        Assert.Equal(1, _tries);

        After(1);
        Assert.Equal(2, _tries);
    }

    /// <summary>
    /// A server that plays, transcodes, or runs a task is left alone, and its idle time starts over.
    /// True: nobody's film stops for a moment because of this.
    /// False: the pause would fall in the middle of a play.
    /// </summary>
    /// <param name="playing">The sessions that play.</param>
    /// <param name="ffmpegs">The ffmpeg processes.</param>
    /// <param name="tasks">The running tasks.</param>
    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(0, 1, 0)]
    [InlineData(0, 0, 1)]
    public void Look_BusyServer_IsLeftAlone(int playing, int ffmpegs, int tasks)
    {
        After(0);
        After(4);
        _now = _now with { Playing = playing, Ffmpegs = ffmpegs, Tasks = Enumerable.Repeat("Task", tasks).ToList() };
        After(60);
        _now = _now with { Playing = 0, Ffmpegs = 0, Tasks = Array.Empty<string>() };
        After(1);
        After(4);

        Assert.Equal(0, _tries);
    }

    /// <summary>
    /// The machine's memory in use leaves out the file cache, which Linux gives up when asked.
    /// True: a server whose cache is full is not shown as out of memory.
    /// False: the log would blame Jellyfin for files the system keeps at hand.
    /// </summary>
    [Fact]
    public void ServerMemory_LeavesOutTheFileCache()
    {
        Assert.Equal((6144L * 1024, 16384L * 1024), UsageReader.ServerMemory(new[] { "MemTotal:       16384 kB", "MemFree:          100 kB", "MemAvailable:   10240 kB" }));
        Assert.Equal((0L, 0L), UsageReader.ServerMemory(new[] { "MemTotal:       16384 kB" }));
        Assert.Equal((0L, 0L), UsageReader.ServerMemory(new[] { "MemTotal: much", "MemAvailable:" }));
    }

    /// <summary>
    /// Giving memory back works on this system, whichever C library it has.
    /// True: a system without the call is passed over.
    /// False: the worker would fail each time on such a system.
    /// </summary>
    [Fact]
    public void GiveBack_DoesNotThrow()
    {
        FreeMemory.GiveBack();
        FreeMemory.TrimNative();
    }

    private static UsageSample Sample()
        => new(new DateTime(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc), 2048 * Megabyte, 400 * Megabyte, 0, TimeSpan.Zero, 90, 0, 0, 0, 0, 0, Array.Empty<string>(), 0, 0, Array.Empty<KeyValuePair<string, int>>());

    private void After(int minutes)
    {
        _now = _now with { At = _now.At.AddMinutes(minutes) };
        _monitor.Look();
    }

    private sealed class Lines : List<string>, ILogger<UsageMonitor>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Add(formatter(state, exception));
    }
}
