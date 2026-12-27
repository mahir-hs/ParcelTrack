using System.Text.Json;
using Confluent.Kafka;
using Microsoft.Extensions.Options;
using ParcelTrack.Shared.Contracts;
using ParcelTrack.Shared.Contracts.Events;
using ParcelTrack.Shared.Messaging;
using ParcelTrack.WebhookDispatchService.Worker.Application;
using ParcelTrack.WebhookDispatchService.Worker.Settings;

namespace ParcelTrack.WebhookDispatchService.Worker;

public sealed class Worker(
    IServiceScopeFactory scopeFactory,
    IOptions<KafkaSettings> kafkaOptions,
    IDeadLetterPublisher deadLetters,
    ILogger<Worker> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = kafkaOptions.Value;

        var config = new ConsumerConfig
        {
            BootstrapServers = settings.BootstrapServers,
            GroupId = "webhook-dispatch-service",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,

            // Slow receivers are retried inline; leave room before Kafka assumes this consumer died
            MaxPollIntervalMs = 900_000
        };

        using var consumer = new ConsumerBuilder<string, string>(config).Build();

        consumer.Subscribe(Topics.ShipmentStatusChanged);

        logger.LogInformation("WebhookDispatchService Kafka consumer started");

        await KafkaConsumerLoop.RunAsync(
            consumer, HandleAsync, deadLetters, Topics.WebhookFailed, logger, stoppingToken);

        consumer.Close();
        logger.LogInformation("WebhookDispatchService Kafka consumer stopped");
    }

    private async Task HandleAsync(ConsumeResult<string, string> result, CancellationToken cancellationToken)
    {
        var @event = JsonSerializer.Deserialize<ShipmentStatusChangedEvent>(result.Message.Value, JsonOptions);
        if (@event is null)
            return;

        await using var scope = scopeFactory.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<WebhookDispatchHandler>()
            .HandleAsync(@event, cancellationToken);
    }
}
