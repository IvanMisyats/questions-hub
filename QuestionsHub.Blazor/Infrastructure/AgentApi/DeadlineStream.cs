namespace QuestionsHub.Blazor.Infrastructure.AgentApi;

/// <summary>
/// A request body whose every read ends at the deadline with an <see cref="OperationCanceledException"/>, for a reader that
/// can't be given the token itself: <c>Request.ReadFormAsync</c> aborts the connection when its token is cancelled, and then
/// no answer can be sent.
/// </summary>
internal sealed class DeadlineStream(Stream body, CancellationToken deadline) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        // Also when the data is there at once: a body that never makes the reader wait must not outrun the deadline
        deadline.ThrowIfCancellationRequested();
        if (!cancellationToken.CanBeCanceled)
            return await body.ReadAsync(buffer, deadline);

        using var either = CancellationTokenSource.CreateLinkedTokenSource(deadline, cancellationToken);
        return await body.ReadAsync(buffer, either.Token);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    // A synchronous read could not be cancelled; the servers don't allow one either
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
