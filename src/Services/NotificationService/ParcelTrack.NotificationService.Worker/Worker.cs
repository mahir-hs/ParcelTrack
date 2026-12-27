using System.Text.Json;
using Confluent.Kafka;
using Microsoft.Extensions.Options;
using ParcelTrack.NotificationService.Application.Handlers;
using ParcelTrack.NotificationService.Worker.Settings;
using ParcelTrack.Shared.Contracts;
using ParcelTrack.Shared.Contracts.Events;
using ParcelTrack.Shared.Messaging;

namespace ParcelTrack.NotificationService.Worker;

/// <summary>
/// Consumes shipment.created and shipment.status.changed from Kafka
/// and dispatches to the appropriate application handler.
/// </summary>
public sealed class Worker(
    ShipmentCreatedHandler createdHandler,
    ShipmentStatusChangedHandler statusChangedHandler,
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
            GroupId = "notification-service",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false  // manual commit — only after successful processing
        };

        using var consumer = new ConsumerBuilder<string, string>(config).Build();

        consumer.Subscribe([Topics.ShipmentCreated, Topics.ShipmentStatusChanged]);

        logger.LogInformation("NotificationService Kafka consumer started");

        await KafkaConsumerLoop.RunAsync(
            consumer, (result, ct) => ProcessMessageAsync(result.Topic, result.Message.Value, ct), deadLetters, Topics.NotificationFailed, logger, stoppingToken);

        consumer.Close();
        logger.LogInformation("NotificationService Kafka consumer stopped");
    }

    private async Task ProcessMessageAsync(string topic, string payload, CancellationToken cancellationToken)
    {
        if (topic == Topics.ShipmentCreated)
        {
            var @event = JsonSerializer.Deserialize<ShipmentCreatedEvent>(payload, JsonOptions);
            if (@event is not null)
                await createdHandler.HandleAsync(@event, cancellationToken);
        }
        else if (topic == Topics.ShipmentStatusChanged)
        {
            var @event = JsonSerializer.Deserialize<ShipmentStatusChangedEvent>(payload, JsonOptions);
            if (@event is not null)
                await statusChangedHandler.HandleAsync(@event, cancellationToken);
        }
        else
        {
            logger.LogWarning("Received message from unexpected topic: {Topic}", topic);
        }
    }
}
