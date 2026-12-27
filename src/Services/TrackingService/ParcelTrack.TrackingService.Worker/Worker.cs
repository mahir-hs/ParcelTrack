using System.Text.Json;
using Confluent.Kafka;
using Microsoft.Extensions.Options;
using ParcelTrack.Shared.Contracts;
using ParcelTrack.Shared.Contracts.Events;
using ParcelTrack.Shared.Messaging;
using ParcelTrack.TrackingService.Application.Handlers;
using ParcelTrack.TrackingService.Worker.Settings;

namespace ParcelTrack.TrackingService.Worker;

public sealed class Worker(
    IServiceScopeFactory scopeFactory,
    IOptions<KafkaSettings> kafkaOptions,
    IDeadLetterPublisher deadLetters,
    ILogger<Worker> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var config = new ConsumerConfig
        {
            BootstrapServers = kafkaOptions.Value.BootstrapServers,
            GroupId = "tracking-service",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false
        };

        using var consumer = new ConsumerBuilder<string, string>(config).Build();
        consumer.Subscribe([Topics.ShipmentCreated, Topics.ShipmentStatusChanged]);

        logger.LogInformation("TrackingService Kafka consumer started");

        await KafkaConsumerLoop.RunAsync(
            consumer, HandleAsync, deadLetters, Topics.TrackingFailed, logger, stoppingToken);

        consumer.Close();
        logger.LogInformation("TrackingService Kafka consumer stopped");
    }

    private async Task HandleAsync(ConsumeResult<string, string> result, CancellationToken cancellationToken)
    {
        // A fresh scope per attempt, so a retry never reuses a DbContext that failed to save
        await using var scope = scopeFactory.CreateAsyncScope();
        await ProcessAsync(scope, result.Topic, result.Message.Value, cancellationToken);
    }

    private async Task ProcessAsync(IServiceScope scope, string topic, string payload, CancellationToken cancellationToken)
    {
        if (topic == Topics.ShipmentCreated)
        {
            var @event = JsonSerializer.Deserialize<ShipmentCreatedEvent>(payload, JsonOptions);
            if (@event is not null)
                await scope.ServiceProvider.GetRequiredService<ShipmentCreatedHandler>()
                    .HandleAsync(@event, cancellationToken);
        }
        else if (topic == Topics.ShipmentStatusChanged)
        {
            var @event = JsonSerializer.Deserialize<ShipmentStatusChangedEvent>(payload, JsonOptions);
            if (@event is not null)
                await scope.ServiceProvider.GetRequiredService<ShipmentStatusChangedHandler>()
                    .HandleAsync(@event, cancellationToken);
        }
    }
}
