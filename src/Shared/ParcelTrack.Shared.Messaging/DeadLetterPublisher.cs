using System.Text;
using Confluent.Kafka;

namespace ParcelTrack.Shared.Messaging;

/// <summary>A message that could not be processed, kept with enough context to replay it.</summary>
public sealed record DeadLetter(
    string Topic,
    string? Key,
    string Value,
    string SourceTopic,
    string Error,
    IReadOnlyDictionary<string, string>? Details = null);

public interface IDeadLetterPublisher
{
    Task PublishAsync(DeadLetter deadLetter, CancellationToken cancellationToken = default);
}

public sealed class KafkaDeadLetterPublisher(string bootstrapServers) : IDeadLetterPublisher, IDisposable
{
    private readonly IProducer<string, string> _producer = new ProducerBuilder<string, string>(
        new ProducerConfig
        {
            BootstrapServers = bootstrapServers,
            Acks = Acks.All,
            EnableIdempotence = true,
            MessageTimeoutMs = 30_000
        }).Build();

    public async Task PublishAsync(DeadLetter deadLetter, CancellationToken cancellationToken = default)
    {
        var headers = new Headers
        {
            { "source-topic", Encoding.UTF8.GetBytes(deadLetter.SourceTopic) },
            { "error", Encoding.UTF8.GetBytes(deadLetter.Error) },
            { "failed-at", Encoding.UTF8.GetBytes(DateTime.UtcNow.ToString("O")) }
        };

        foreach (var (name, value) in deadLetter.Details ?? new Dictionary<string, string>())
            headers.Add(name, Encoding.UTF8.GetBytes(value));

        await _producer.ProduceAsync(
            deadLetter.Topic,
            new Message<string, string> { Key = deadLetter.Key!, Value = deadLetter.Value, Headers = headers },
            cancellationToken);
    }

    public void Dispose() => _producer.Dispose();
}
