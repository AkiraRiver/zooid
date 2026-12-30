using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Siphonophore.Stolon;

namespace Jellyfin.Plugin.Zooid.Utilities;

/// <summary>
/// A write through wrapper that holds writes to the rate of a <see cref="SpeedBucket"/>, for an answer Jellyfin writes itself.
/// It leaves the inner stream open.
/// </summary>
public sealed class ThrottledWriteStream : Stream
{
    private readonly Stream _inner;
    private readonly SpeedBucket _bucket;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    /// <summary>
    /// Initializes a new instance of the <see cref="ThrottledWriteStream"/> class.
    /// </summary>
    /// <param name="inner">The stream to write to.</param>
    /// <param name="bucket">The rate, shared with any other stream held to it.</param>
    /// <param name="delay">Waits, so a test need not, or null to wait in real time.</param>
    public ThrottledWriteStream(Stream inner, SpeedBucket bucket, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(bucket);
        _inner = inner;
        _bucket = bucket;
        _delay = delay ?? Task.Delay;
    }

    /// <inheritdoc />
    public override bool CanRead => false;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => true;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override void Flush() => throw new NotSupportedException();

    /// <inheritdoc />
    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc />
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        var wait = _bucket.Take(buffer.Length);
        if (wait > TimeSpan.Zero)
        {
            await _delay(wait, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();
}
