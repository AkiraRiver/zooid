using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.Zooid.Services.Usage;

/// <summary>What the Jellyfin process used at one moment, and what Zooid held in it.</summary>
/// <param name="At">When it was read, in UTC.</param>
/// <param name="Memory">The memory of the whole Jellyfin process, in bytes.</param>
/// <param name="Managed">The part of it .NET manages, for Jellyfin and every plugin.</param>
/// <param name="Allocated">The bytes .NET handed out since the server started.</param>
/// <param name="Cpu">The processor time used since the server started.</param>
/// <param name="Threads">The threads of the process.</param>
/// <param name="ServerUsed">The memory in use on the machine, without the file cache, or 0 when it is not known.</param>
/// <param name="ServerTotal">The machine's memory, or 0 when it is not known.</param>
/// <param name="Playing">The sessions that play something.</param>
/// <param name="Ffmpegs">The ffmpeg processes that run.</param>
/// <param name="FfmpegMemory">The memory of those, in bytes.</param>
/// <param name="Tasks">The scheduled tasks that run.</param>
/// <param name="RequestsIn">The requests Zooid took from other servers since the server started.</param>
/// <param name="RequestsOut">The requests Zooid sent to other servers since the server started.</param>
/// <param name="Held">What Zooid holds in memory, by name.</param>
public sealed record UsageSample(
    DateTime At,
    long Memory,
    long Managed,
    long Allocated,
    TimeSpan Cpu,
    int Threads,
    long ServerUsed,
    long ServerTotal,
    int Playing,
    int Ffmpegs,
    long FfmpegMemory,
    IReadOnlyList<string> Tasks,
    long RequestsIn,
    long RequestsOut,
    IReadOnlyList<KeyValuePair<string, int>> Held)
{
    /// <summary>Gets a value indicating whether nothing plays, transcodes, or runs as a task.</summary>
    public bool IsIdle => Playing == 0 && Ffmpegs == 0 && Tasks.Count == 0;
}
