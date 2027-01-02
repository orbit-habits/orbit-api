using Orbit.Api.Authentication;

namespace Orbit.Api.Streaming;

/// <summary>
/// Another host can revoke access without notifying the local stream. Check each outgoing batch
/// in a separate scope because the export may still be reading rows on the request's DbContext.
/// </summary>
internal sealed class AuthorizedResponseStream(Stream destination, HttpContext http, RequestCredential credential) : Stream
{
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        http.RequestAborted.ThrowIfCancellationRequested();
        await using var scope = http.RequestServices.CreateAsyncScope();
        if (!await credential.IsActiveAsync(scope.ServiceProvider, cancellationToken))
        {
            http.Abort();
            throw new IOException("Access to this stream has ended.");
        }

        await destination.WriteAsync(buffer, cancellationToken);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task FlushAsync(CancellationToken cancellationToken) => destination.FlushAsync(cancellationToken);
    public override void Flush() => destination.Flush();
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
