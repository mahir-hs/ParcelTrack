using System.Text.Json;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;

namespace ParcelTrack.Shared.Messaging;

/// <summary>
/// The consume loop shared by every consumer. A message's offset is committed only once it has been
/// handled or stored in a dead-letter topic, so a failure can never be skipped by a later commit.
/// Delivery is at-least-once: handlers must be safe to run twice for the same message.
/// </summary>
public static class KafkaConsumerLoop
{
    public const int MaxAttempts = 5;

    public static async Task RunAsync(
        IConsumer<string, string> consumer,
        Func<ConsumeResult<string, string>, CancellationToken, Task> handle,
        IDeadLetterPublisher deadLetters,
        string deadLetterTopic,
        ILogger logger,
        CancellationToken stoppingToken,
        TimeSpan? retryDelay = null)
    {
        var baseDelay = retryDelay ?? TimeSpan.FromSeconds(1);

        // Consume blocks its thread; do not block host startup
        await Task.Yield();

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                ConsumeResult<string, string>? result;
                try
                {
                    result = consumer.Consume(stoppingToken);
                }
                catch (ConsumeException ex)
                {
                    logger.LogError(ex, "Kafka consume error: {Reason}", ex.Error.Reason);
                    await Task.Delay(baseDelay * 5, stoppingToken);
                    continue;
                }

                if (result?.Message?.Value is null)
                    continue;

                if (!await TryCompleteAsync(result, handle, deadLetters, deadLetterTopic, baseDelay, logger, stoppingToken))
                {
                    // Neither handled nor dead-lettered: rewind so the same message is read again
                    consumer.Seek(result.TopicPartitionOffset);
                    await Task.Delay(baseDelay * 5, stoppingToken);
                    continue;
                }

                try
                {
                    consumer.Commit(result);
                }
                catch (KafkaException ex)
                {
                    logger.LogWarning(ex, "Offset commit failed; the message may be delivered again");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown
        }
    }

    private static async Task<bool> TryCompleteAsync(
        ConsumeResult<string, string> result,
        Func<ConsumeResult<string, string>, CancellationToken, Task> handle,
        IDeadLetterPublisher deadLetters,
        string deadLetterTopic,
        TimeSpan baseDelay,
        ILogger logger,
        CancellationToken stoppingToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await handle(result, stoppingToken);
                return true;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            // Unreadable JSON will not become readable, so it skips the retries
            catch (Exception ex) when (attempt < MaxAttempts && ex is not JsonException)
            {
                logger.LogWarning(ex, "Attempt {Attempt}/{Max} failed for {Offset}",
                    attempt, MaxAttempts, result.TopicPartitionOffset);
                await Task.Delay(baseDelay * Math.Pow(2, attempt - 1), stoppingToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Giving up on {Offset}; moving it to {Topic}",
                    result.TopicPartitionOffset, deadLetterTopic);

                try
                {
                    await deadLetters.PublishAsync(new DeadLetter(
                        deadLetterTopic,
                        result.Message.Key,
                        result.Message.Value,
                        result.Topic,
                        ex.Message,
                        new Dictionary<string, string>
                        {
                            ["source-offset"] = $"{result.Partition.Value}:{result.Offset.Value}"
                        }), stoppingToken);
                    return true;
                }
                catch (Exception publishError) when (publishError is not OperationCanceledException)
                {
                    logger.LogError(publishError, "Could not write to {Topic}", deadLetterTopic);
                    return false;
                }
            }
        }
    }
}
