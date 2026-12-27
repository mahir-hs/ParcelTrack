using ParcelTrack.Shared.Contracts;
using ParcelTrack.Shared.Contracts.Events;
using ParcelTrack.ShipmentService.Application.Commands;
using ParcelTrack.ShipmentService.Application.DTOs;
using ParcelTrack.ShipmentService.Application.Interfaces;
using ParcelTrack.ShipmentService.Application.Mappings;
using ParcelTrack.ShipmentService.Domain.Entities;
using ParcelTrack.ShipmentService.Domain.Exceptions;

namespace ParcelTrack.ShipmentService.Application.Handler;

public sealed class CreateShipmentCommandHandler(
    IShipmentRepository repository,
    IEventProducer eventProducer,
    IUnitOfWork unitOfWork,
    IIdempotencyService idempotency)
{
    private readonly IShipmentRepository _repository = repository;
    private readonly IEventProducer _eventProducer = eventProducer;
    private readonly IUnitOfWork _unitOfWork = unitOfWork;
    private readonly IIdempotencyService _idempotency = idempotency;

    public async Task<ShipmentDto> Handle(
        CreateShipmentCommand command,
        CancellationToken cancellationToken = default)
    {
        // 0. Idempotency — return cached result if this tenant already processed this key.
        // Keys are client-supplied, so without TenantId one tenant could read another's shipment.
        var idempotencyKey = command.IdempotencyKey is null
            ? null
            : $"idempotency:create-shipment:{command.TenantId}:{command.IdempotencyKey}";

        if (idempotencyKey is not null)
        {
            var cached = await _idempotency.GetAsync<ShipmentDto>(idempotencyKey, cancellationToken);
            if (cached is not null)
                return cached;
        }

        // 1. Duplicate check — same tracking number within the same tenant
        var existing = await _repository.GetByTrackingNumberAsync(
            command.TrackingNumber,
            cancellationToken);

        if (existing is not null)
            throw new DuplicateTrackingNumberException(command.TrackingNumber);

        // 2. Create the aggregate via factory method
        var shipment = Shipment.Create(
            command.TrackingNumber,
            command.CarrierType,
            command.BuyerEmail,
            command.UserId,
            command.TenantId,
            command.DestinationCity);

        // 3. Persist
        await _repository.AddAsync(shipment, cancellationToken);

        // 4. Publish Kafka event so Tracking Service starts watching
        await _eventProducer.PublishAsync(
            Topics.ShipmentCreated,
            new ShipmentCreatedEvent(
                shipment.Id,
                shipment.TrackingNumber,
                shipment.CarrierType.ToString(),
                shipment.UserId,
                shipment.TenantId,
                shipment.BuyerEmail,
                shipment.CreatedAt),
            cancellationToken);

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        // 5. Map to DTO and cache for idempotency (24 h TTL)
        var result = shipment.ToDto();

        if (idempotencyKey is not null)
            await _idempotency.SetAsync(
                idempotencyKey,
                result,
                TimeSpan.FromHours(24),
                cancellationToken);

        return result;
    }
}