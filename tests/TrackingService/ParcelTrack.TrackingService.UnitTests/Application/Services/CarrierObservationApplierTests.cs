using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ParcelTrack.Shared.Contracts.Events;
using ParcelTrack.TrackingService.Application.DTOs;
using ParcelTrack.TrackingService.Application.Interfaces;
using ParcelTrack.TrackingService.Application.Services;
using ParcelTrack.TrackingService.Domain.Entities;
using ParcelTrack.TrackingService.Domain.Enums;

namespace ParcelTrack.TrackingService.UnitTests.Application.Services;

public sealed class CarrierObservationApplierTests
{
    [Fact]
    public async Task ApplyAsync_WhenPublishFails_ShouldStillSeeTheChangeNextTime()
    {
        var publisher = new Mock<ICarrierEventPublisher>();
        publisher
            .SetupSequence(p => p.PublishObservationAsync(
                It.IsAny<CarrierStatusObservedEvent>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("kafka down"))
            .Returns(Task.CompletedTask);
        var applier = new CarrierObservationApplier(
            publisher.Object, NullLogger<CarrierObservationApplier>.Instance);
        var now = DateTime.UtcNow;
        var shipment = TrackedShipment.Create(
            Guid.NewGuid(), "T-1", CarrierType.Pathao, Guid.NewGuid(), Guid.NewGuid(), null, now);
        var delivered = new CarrierTrackingResult
        {
            TrackingNumber = "T-1",
            Status = CarrierStatus.Delivered,
            RawStatus = "Delivered",
            Description = "Delivered",
            OccurredAt = now,
            Carrier = CarrierType.Pathao
        };

        await applier.Invoking(a => a.ApplyAsync(shipment, delivered, now))
            .Should().ThrowAsync<InvalidOperationException>();
        shipment.IsActive.Should().BeTrue();
        shipment.LastKnownStatus.Should().Be(CarrierStatus.Created);

        (await applier.ApplyAsync(shipment, delivered, now)).Should().BeTrue();
        shipment.IsActive.Should().BeFalse();
    }
}
