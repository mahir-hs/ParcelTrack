namespace ParcelTrack.ShipmentService.Infrastructure.Messaging;

/// <summary>Kafka could not be reached. The message itself is not at fault.</summary>
public sealed class BrokerUnavailableException(string message, Exception innerException)
    : Exception(message, innerException);
