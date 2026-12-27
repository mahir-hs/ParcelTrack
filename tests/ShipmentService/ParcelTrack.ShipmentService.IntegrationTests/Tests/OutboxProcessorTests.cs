using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using ParcelTrack.Shared.Contracts;
using ParcelTrack.ShipmentService.Infrastructure.Interfaces;
using ParcelTrack.ShipmentService.Infrastructure.Persistence;
using ParcelTrack.ShipmentService.IntegrationTests.Auth;
using ParcelTrack.ShipmentService.IntegrationTests.Collections;
using ParcelTrack.ShipmentService.IntegrationTests.Fixtures;
using ParcelTrack.ShipmentService.IntegrationTests.Helpers;
using System.Collections.Concurrent;
using System.Net.Http.Json;

namespace ParcelTrack.ShipmentService.IntegrationTests.Tests;

/// <summary>
/// Runs the real OutboxProcessor against PostgreSQL; only the Kafka client is replaced.
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public sealed class OutboxProcessorTests(PostgresContainerFixture postgres)
{
    [Fact]
    public async Task CreatedShipment_IsPublishedOnce_AndMarkedProcessed()
    {
        // Arrange — own database, so hosts from other tests cannot claim this test's messages
        var ct = TestContext.Current.CancellationToken;
        var connectionString = new NpgsqlConnectionStringBuilder(postgres.ConnectionString)
        {
            Database = $"outbox_{Guid.NewGuid():N}"
        }.ConnectionString;

        var kafka = new RecordingKafkaProducer();
        await using var baseFactory = new ShipmentServiceFactory(connectionString);
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IKafkaProducer>();
                services.AddSingleton<IKafkaProducer>(kafka);
            }));

        var trackingNumber = $"TRK-{Guid.NewGuid():N}";

        // Act
        var response = await factory.CreateClient()
            .WithClaims(TestClaimsFactory.DefaultClaims())
            .PostAsJsonAsync("/v1/shipments", new
            {
                TrackingNumber = trackingNumber,
                CarrierType = "Steadfast",
                DestinationCity = "Dhaka"
            }, ct);
        response.EnsureSuccessStatusCode();

        // Assert — the processor polls every 5 seconds
        var processed = false;
        for (var i = 0; i < 60 && !processed; i++)
        {
            await Task.Delay(500, ct);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ShipmentDbContext>();
            processed = await db.OutboxMessages.AnyAsync(m => m.ProcessedAt != null, ct);
        }

        processed.Should().BeTrue("the outbox message should be published and marked processed");

        // Outlive one more polling cycle to prove the message is not sent again
        await Task.Delay(TimeSpan.FromSeconds(6), ct);

        var message = kafka.Messages.Should().ContainSingle().Subject;
        message.Topic.Should().Be(Topics.ShipmentCreated);
        message.Payload.Should().Contain(trackingNumber);
    }

    private sealed class RecordingKafkaProducer : IKafkaProducer
    {
        public ConcurrentQueue<(string Topic, string Payload)> Messages { get; } = new();

        public Task ProduceAsync(
            string topic, string type, string payload, CancellationToken cancellationToken = default)
        {
            Messages.Enqueue((topic, payload));
            return Task.CompletedTask;
        }
    }
}
