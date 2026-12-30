using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Jellyfin.Plugin.Zooid.Utilities;
using Siphonophore.Stolon;
using Xunit;

namespace Jellyfin.Plugin.Zooid.Tests.Utilities;

/// <summary>
/// Writes pass through whole and wait as long as the shared speed asks.
/// </summary>
public sealed class ThrottledWriteStreamTests
{
    /// <summary>
    /// Every byte arrives, the wait is what the speed asks for, and the inner stream stays open.
    /// True: a transcoded segment is held to the connection's link speed as a file is.
    /// False: a transcode would pass a link's speed limit by, or close the answer it writes to.
    /// </summary>
    [Fact]
    public async Task WriteAsync_WaitsForTheSpeedAndLeavesTheInnerOpen()
    {
        var waits = new List<TimeSpan>();
        using var inner = new MemoryStream();
        var bucket = new SpeedBucket(1000, 0, () => TimeSpan.Zero);
        await using (var stream = new ThrottledWriteStream(inner, bucket, (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        }))
        {
            await stream.WriteAsync(new byte[500]);
            await stream.WriteAsync(new byte[1000], 0, 1000);
        }

        Assert.Equal(1500, inner.Length);
        Assert.Equal(new[] { TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1.5) }, waits);
        Assert.True(inner.CanWrite);
    }
}
