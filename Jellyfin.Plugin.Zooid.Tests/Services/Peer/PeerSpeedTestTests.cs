using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Zooid.Models.Configuration;
using Jellyfin.Plugin.Zooid.Services.Peer;
using Jellyfin.Plugin.Zooid.Tests.Fakes;
using Jellyfin.Plugin.Zooid.Utilities;
using Microsoft.AspNetCore.Http;
using Siphonophore.Stolon;
using Xunit;

namespace Jellyfin.Plugin.Zooid.Tests.Services.Peer;

/// <summary>
/// A speed test measures one connection when asked, and says plainly why it cannot.
/// </summary>
public sealed class PeerSpeedTestTests
{
    private static readonly SourceServer Server = new() { Key = "a", Name = "Friend", Url = "http://a:8096", Identity = new ConnectionIdentity { Accepted = true } };

    /// <summary>
    /// The latency calls come first, then one read of the most a test may ask for.
    /// True: the numbers are those of the connection.
    /// False: the page would show a speed no bytes were read for.
    /// </summary>
    [Fact]
    public async Task RunAsync_MeasuresLatencyThenSpeed()
    {
        var asked = new List<string>();
        using var handler = new StubHandler(request =>
        {
            asked.Add(request.RequestUri!.Query);
            return Bytes(asked.Count > PeerSpeedTest.Calls + 1 ? 4_000_000 : 1);
        });

        var result = await new PeerSpeedTest(new LinkStubClientFactory(handler), TimeProvider.System).RunAsync(Server, CancellationToken.None);

        Assert.Equal(200, result.Status);
        Assert.True(result.Mbps > 0);
        Assert.Equal(PeerSpeedTest.Calls + 2, asked.Count);
        Assert.Equal("?bytes=" + PeerSpeedSource.MaxBytes, asked[^1]);
    }

    /// <summary>
    /// A server without the test, one that is busy, and one that cannot be reached each say so.
    /// True: the admin knows what to do next.
    /// False: a friend's old version would read as a broken connection.
    /// </summary>
    /// <param name="answer">The other server's status, or 0 for none.</param>
    /// <param name="status">The result's status.</param>
    /// <param name="message">The result's message.</param>
    [Theory]
    [InlineData(404, 404, "Friend runs a Zooid without the speed test.")]
    [InlineData(429, 429, "A test of this connection is already running.")]
    [InlineData(0, 502, "Friend could not be reached.")]
    public async Task RunAsync_CannotMeasure_SaysWhy(int answer, int status, string message)
    {
        using var handler = new StubHandler(_ => answer == 0 ? throw new HttpRequestException("down") : new HttpResponseMessage((HttpStatusCode)answer));

        var result = await new PeerSpeedTest(new LinkStubClientFactory(handler), TimeProvider.System).RunAsync(Server, CancellationToken.None);

        Assert.Equal((status, message), (result.Status, ReasonText.English(result.Message)));
    }

    /// <summary>
    /// The source sends exactly the bytes asked for, and one test at a time for each connection.
    /// True: a connection cannot use the test to fill this server's upload.
    /// False: a caller could run any number at once.
    /// </summary>
    [Fact]
    public async Task WriteAsync_SendsTheBytesOnceAtATime()
    {
        var source = new PeerSpeedSource();
        var gate = new TaskCompletionSource();
        var held = new DefaultHttpContext();
        held.Response.Body = new HeldStream(gate.Task);
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        var first = source.WriteAsync(held, "a", 10, null);
        var second = await source.WriteAsync(context, "A", 100_000, null);
        var other = await source.WriteAsync(context, "b", 100_000, null);
        gate.SetResult();

        Assert.True(await first);
        Assert.Equal((false, true, 100_000L), (second, other, context.Response.Body.Length));
        Assert.True(await source.WriteAsync(context, "a", 1, null));
    }

    private static HttpResponseMessage Bytes(int count)
    {
        var content = new ByteArrayContent(new byte[count]);
        content.Headers.ContentType = new("application/octet-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    /// <summary>A stream whose writes wait for a signal.</summary>
    private sealed class HeldStream(Task signal) : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => await signal;
    }
}
