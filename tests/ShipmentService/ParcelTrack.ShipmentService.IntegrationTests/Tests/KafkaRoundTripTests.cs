using Confluent.Kafka;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Npgsql;
using ParcelTrack.Shared.Contracts;
using ParcelTrack.Shared.Contracts.Events;
using ParcelTrack.ShipmentService.Application.DTOs;
using ParcelTrack.ShipmentService.Domain.Enums;
using ParcelTrack.ShipmentService.IntegrationTests.Auth;
using ParcelTrack.ShipmentService.IntegrationTests.Collections;
using ParcelTrack.ShipmentService.IntegrationTests.Fixtures;
using ParcelTrack.ShipmentService.IntegrationTests.Helpers;
using System.Net.Http.Json;
using System.Text.Json;
using Testcontainers.Kafka;

namespace ParcelTrack.ShipmentService.IntegrationTests.Tests;

/// <summary>
/// Follows a shipment through real PostgreSQL and Kafka: API → outbox → Kafka, then a courier
/// observation → consumer → state machine → outbox → Kafka.
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public sealed class KafkaRoundTripTests(PostgresContainerFixture postgres) : IAsyncLifetime
{
    private readonly KafkaContainer _kafka = new KafkaBuilder("confluentinc/cp-kafka:7.6.0").Build();

    public async ValueTask InitializeAsync() => await _kafka.StartAsync();
    public async ValueTask DisposeAsync() => await _kafka.DisposeAsync();

    [Fact]
    public async Task Shipment_TravelsFromApiToKafka_AndCourierDeliveryComesBack()
    {
        var ct = TestContext.Current.CancellationToken;
        var bootstrap = _kafka.GetBootstrapAddress().Replace("PLAINTEXT://", "").TrimEnd('/');
        var database = new NpgsqlConnectionStringBuilder(postgres.ConnectionString)
        {
            Database = $"kafka_{Guid.NewGuid():N}"
        }.ConnectionString;

        await using var baseFactory = new ShipmentServiceFactory(database);
        await using var factory = baseFactory.WithWebHostBuilder(b => b.UseSetting("Kafka:BootstrapServers", bootstrap)
            .ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Kafka:BootstrapServers"] = bootstrap })));
        var client = factory.CreateClient().WithClaims(TestClaimsFactory.DefaultClaims());

        var response = await client.PostAsJsonAsync("/v1/shipments",
            new { TrackingNumber = $"TRK-{Guid.NewGuid():N}", CarrierType = "Pathao" }, ct);
        response.EnsureSuccessStatusCode();
        var shipment = (await response.Content.ReadFromJsonAsync<ShipmentDto>(ct))!;

        Read(bootstrap, Topics.ShipmentCreated).Should().Contain(shipment.TrackingNumber);

        using (var producer = new ProducerBuilder<string, string>(
            new ProducerConfig { BootstrapServers = bootstrap }).Build())
        {
            await producer.ProduceAsync(Topics.CarrierStatusObserved, new Message<string, string>
            {
                Key = shipment.TrackingNumber,
                Value = JsonSerializer.Serialize(new CarrierStatusObservedEvent(
                    shipment.Id, shipment.TrackingNumber, shipment.TenantId, shipment.UserId,
                    "Pathao", "Delivered", "Delivered", "Delivered", null, DateTime.UtcNow))
            }, ct);
        }

        Read(bootstrap, Topics.ShipmentStatusChanged).Should()
            .Contain(shipment.TrackingNumber).And.Contain("Delivered");

        var final = await client.GetFromJsonAsync<ShipmentDto>($"/v1/shipments/{shipment.Id}", ct);
        final!.Status.Should().Be(ShipmentStatus.Delivered);
    }

    private static string Read(string bootstrap, string topic)
    {
        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = bootstrap,
            GroupId = Guid.NewGuid().ToString(),
            AutoOffsetReset = AutoOffsetReset.Earliest,
            AllowAutoCreateTopics = true
        }).Build();
        consumer.Subscribe(topic);

        for (var deadline = DateTime.UtcNow.AddSeconds(90); DateTime.UtcNow < deadline;)
        {
            try
            {
                if (consumer.Consume(TimeSpan.FromSeconds(2)) is { } result)
                    return result.Message.Value;
            }
            catch (ConsumeException)
            {
                // The topic does not exist until the first message is published
            }
        }

        throw new TimeoutException($"Nothing arrived on {topic}");
    }
}
