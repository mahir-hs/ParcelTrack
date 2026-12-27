using System.Text.Json;
using Confluent.Kafka;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ParcelTrack.Shared.Messaging;

namespace ParcelTrack.WebhookDispatchService.UnitTests.Messaging;

public sealed class KafkaConsumerLoopTests
{
    private readonly Mock<IConsumer<string, string>> _consumer = new();
    private readonly Mock<IDeadLetterPublisher> _deadLetters = new();
    private int _handled;

    [Fact]
    public async Task FailingOnce_ShouldRetryThenCommit()
    {
        await RunAsync(() => _handled == 1 ? throw new InvalidOperationException("blip") : Task.CompletedTask);

        _handled.Should().Be(2);
        VerifyCommits(Times.Once());
        VerifyDeadLetters(Times.Never());
    }

    [Fact]
    public async Task FailingAlways_ShouldDeadLetterThenCommit()
    {
        await RunAsync(() => throw new InvalidOperationException("broken"));

        _handled.Should().Be(KafkaConsumerLoop.MaxAttempts);
        VerifyDeadLetters(Times.Once());
        VerifyCommits(Times.Once());
    }

    [Fact]
    public async Task UnreadableJson_ShouldDeadLetterWithoutRetrying()
    {
        await RunAsync(() => throw new JsonException("bad"));

        _handled.Should().Be(1);
        VerifyDeadLetters(Times.Once());
    }

    [Fact]
    public async Task DeadLetterFailing_ShouldRewindAndNotCommit()
    {
        _deadLetters
            .Setup(d => d.PublishAsync(It.IsAny<DeadLetter>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("kafka down"));

        await RunAsync(() => throw new JsonException("bad"));

        _consumer.Verify(c => c.Seek(It.IsAny<TopicPartitionOffset>()), Times.Once);
        VerifyCommits(Times.Never());
    }

    private async Task RunAsync(Func<Task> handler)
    {
        using var stop = new CancellationTokenSource();
        var delivered = false;
        _consumer
            .Setup(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (delivered)
                {
                    stop.Cancel();
                    throw new OperationCanceledException(stop.Token);
                }

                delivered = true;
                return new ConsumeResult<string, string>
                {
                    Topic = "source",
                    Partition = 0,
                    Offset = 7,
                    Message = new Message<string, string> { Key = "k", Value = "v" }
                };
            });

        await KafkaConsumerLoop.RunAsync(
            _consumer.Object,
            (_, _) => { _handled++; return handler(); },
            _deadLetters.Object, "dead", NullLogger.Instance, stop.Token, TimeSpan.FromMilliseconds(1));
    }

    private void VerifyCommits(Times times) =>
        _consumer.Verify(c => c.Commit(It.IsAny<ConsumeResult<string, string>>()), times);

    private void VerifyDeadLetters(Times times) =>
        _deadLetters.Verify(d => d.PublishAsync(It.IsAny<DeadLetter>(), It.IsAny<CancellationToken>()), times);
}
