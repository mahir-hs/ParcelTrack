using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ParcelTrack.Shared.Messaging;
using ParcelTrack.ShipmentService.Infrastructure.BackgroundServices;

namespace ParcelTrack.ShipmentService.Infrastructure.Extensions;

public static class BackgroundServiceExtensions
{
    public static IServiceCollection AddBackgroundServices(this IServiceCollection services)
    {
        services.AddSingleton<IDeadLetterPublisher>(sp => new KafkaDeadLetterPublisher(
            sp.GetRequiredService<IConfiguration>()["Kafka:BootstrapServers"] ?? "localhost:9092"));
        services.AddHostedService<OutboxProcessor>();
        services.AddHostedService<CarrierObservationConsumer>();

        return services;
    }
}