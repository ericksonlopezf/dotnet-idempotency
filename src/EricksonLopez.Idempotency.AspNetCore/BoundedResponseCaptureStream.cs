// Copyright © Erickson Lopez. MIT License.
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Idempotency.AspNetCore;

/// <summary>
/// Intercepts response body writes up to a configured byte limit.
/// When the limit is exceeded, memory buffering is abandoned and bytes are streamed directly
/// to the target response stream, preventing OutOfMemoryException and Large Object Heap exhaustion.
/// </summary>
internal sealed class BoundedResponseCaptureStream : Stream
{
    private readonly Stream _targetStream;
    private readonly long _maxLimit;
    private readonly MemoryStream _buffer = new();
    private bool _limitExceeded;
    private bool _flushedToTarget;

    public BoundedResponseCaptureStream(Stream targetStream, long maxLimit)
    {
        _targetStream = targetStream ?? throw new ArgumentNullException(nameof(targetStream));
        _maxLimit = maxLimit;
    }

    public bool LimitExceeded => _limitExceeded;

    public byte[] GetCapturedBytes()
    {
        return _limitExceeded ? Array.Empty<byte>() : _buffer.ToArray();
    }

    public ReadOnlyMemory<byte> GetCapturedMemory()
    {
        if (_limitExceeded || _buffer.Length == 0)
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        return _buffer.TryGetBuffer(out var segment)
            ? segment.AsMemory()
            : _buffer.ToArray();
    }

    public async Task FlushToTargetAsync(CancellationToken cancellationToken = default)
    {
        if (!_flushedToTarget && !_limitExceeded)
        {
            _buffer.Position = 0;
            await _buffer.CopyToAsync(_targetStream, cancellationToken).ConfigureAwait(false);
            _flushedToTarget = true;
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_limitExceeded)
        {
            await _targetStream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_buffer.Length + buffer.Length > _maxLimit)
        {
            _limitExceeded = true;
            _buffer.Position = 0;
            await _buffer.CopyToAsync(_targetStream, cancellationToken).ConfigureAwait(false);
            _buffer.SetLength(0);
            _flushedToTarget = true;
            await _targetStream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            return;
        }

        await _buffer.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        await WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (_limitExceeded)
        {
            _targetStream.Write(buffer, offset, count);
            return;
        }

        if (_buffer.Length + count > _maxLimit)
        {
            _limitExceeded = true;
            _buffer.Position = 0;
            _buffer.CopyTo(_targetStream);
            _buffer.SetLength(0);
            _flushedToTarget = true;
            _targetStream.Write(buffer, offset, count);
            return;
        }

        _buffer.Write(buffer, offset, count);
    }

    public override void Flush()
    {
        if (_limitExceeded)
        {
            _targetStream.Flush();
        }
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        return _limitExceeded ? _targetStream.FlushAsync(cancellationToken) : Task.CompletedTask;
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _limitExceeded ? (_targetStream.CanSeek ? _targetStream.Length : 0) : _buffer.Length;
    public override long Position { get => _buffer.Position; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _buffer.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await _buffer.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
