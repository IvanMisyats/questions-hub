using System.IO.Pipelines;
using FluentAssertions;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using Xunit;

namespace QuestionsHub.UnitTests;

public class DeadlineStreamTests
{
    private static readonly byte[] Bytes = [1, 2, 3, 4, 5];

    [Fact]
    public async Task Read_BeforeTheDeadline_PassesTheBytesOn()
    {
        using var deadline = new CancellationTokenSource();
        await using var stream = new DeadlineStream(new MemoryStream(Bytes), deadline.Token);
        using var copy = new MemoryStream();

        await stream.CopyToAsync(copy);

        copy.ToArray().Should().Equal(Bytes);
    }

    [Fact]
    public async Task Read_AfterTheDeadline_EndsEvenWhenTheDataIsThere()
    {
        using var deadline = new CancellationTokenSource();
        await using var stream = new DeadlineStream(new AlwaysReady(), deadline.Token);
        (await stream.ReadAsync(new byte[2])).Should().Be(2);

        await deadline.CancelAsync();

        await stream.Awaiting(s => s.ReadAsync(new byte[2]).AsTask()).Should().ThrowAsync<OperationCanceledException>();
        await stream.Awaiting(s => s.ReadAsync(new byte[2], 0, 2)).Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>The deadline or the caller's token, whichever comes first, ends a read that waits for data.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Read_ThatWaits_IsEndedByEitherToken(bool callerHasAToken, bool deadlineComes)
    {
        var pipe = new Pipe();
        using var deadline = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        await using var stream = new DeadlineStream(pipe.Reader.AsStream(), deadline.Token);

        var read = stream.ReadAsync(new byte[2], callerHasAToken ? caller.Token : CancellationToken.None).AsTask();
        read.IsCompleted.Should().BeFalse();
        await (deadlineComes ? deadline : caller).CancelAsync();

        await read.Awaiting(r => r.WaitAsync(TimeSpan.FromSeconds(10))).Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>A source that never makes the reader wait and doesn't look at the token.</summary>
    private sealed class AlwaysReady : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => new(buffer.Length);
    }
}
