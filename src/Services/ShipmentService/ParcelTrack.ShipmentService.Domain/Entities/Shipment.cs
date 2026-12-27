using ParcelTrack.ShipmentService.Domain.Enums;
using ParcelTrack.ShipmentService.Domain.Exceptions;

namespace ParcelTrack.ShipmentService.Domain.Entities;

public sealed class Shipment
{
    // ── Configuration ──────────────────────────────────────────
    private const int MaxDeliveryAttempts = 3;

    private static readonly Dictionary<ShipmentStatus, ShipmentStatus[]> AllowedTransitions = new()
    {
        { ShipmentStatus.Created,        [ShipmentStatus.InTransit, ShipmentStatus.Cancelled] },
        { ShipmentStatus.InTransit,      [ShipmentStatus.OutForDelivery, ShipmentStatus.Failed, ShipmentStatus.Cancelled] },
        { ShipmentStatus.OutForDelivery, [ShipmentStatus.Delivered, ShipmentStatus.Failed, ShipmentStatus.Cancelled] },
        { ShipmentStatus.Failed,         [ShipmentStatus.OutForDelivery, ShipmentStatus.Cancelled] },   // retry allowed
        { ShipmentStatus.Delivered,      [] },                                // terminal
        { ShipmentStatus.Cancelled,      [] },                                // terminal
    };

    // ── Properties ─────────────────────────────────────────────
    public Guid Id { get; private set; }
    public string TrackingNumber { get; private set; } = string.Empty;
    public CarrierType CarrierType { get; private set; }
    public ShipmentStatus Status { get; private set; }
    public string? BuyerEmail { get; private set; }  // nullable — B2B tenants may omit
    public string? DestinationCity { get; private set; }
    public int DeliveryAttempts { get; private set; }  // exposed for DTOs and business reporting
    public Guid UserId { get; private set; }
    public Guid TenantId { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime UpdatedAt { get; private set; }

    private readonly List<ShipmentEvent> _events = [];
    public IReadOnlyCollection<ShipmentEvent> Events => _events.AsReadOnly();

    // ── EF Core constructor ─────────────────────────────────────
    private Shipment() { }

    // ── Factory method ──────────────────────────────────────────
    public static Shipment Create(
        string trackingNumber,
        CarrierType carrierType,
        string? buyerEmail,
        Guid userId,
        Guid tenantId,
        string? destinationCity = null)
    {
        var shipment = new Shipment
        {
            Id = Guid.NewGuid(),
            TrackingNumber = trackingNumber,
            CarrierType = carrierType,
            Status = ShipmentStatus.Created,
            BuyerEmail = buyerEmail,
            DestinationCity = destinationCity,
            DeliveryAttempts = 0,
            UserId = userId,
            TenantId = tenantId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        shipment._events.Add(new ShipmentEvent(
            shipment.Id,
            ShipmentStatus.Created,
            "Shipment registered in ParcelTrack.",
            string.Empty));

        return shipment;
    }

    // ── Behaviour ───────────────────────────────────────────────

    public void UpdateStatus(ShipmentStatus newStatus, string description, string? location)
    {
        // 1. Block all transitions out of terminal states first
        if (IsTerminal)
            throw new ShipmentAlreadyTerminatedException(Id, Status);

        // 2. Validate transition against state machine
        if (!AllowedTransitions[Status].Contains(newStatus))
            throw new InvalidShipmentStatusTransitionException(Id, Status, newStatus);

        // 3. Enforce max delivery attempt rule on retry
        if (newStatus == ShipmentStatus.OutForDelivery)
        {
            if (DeliveryAttempts >= MaxDeliveryAttempts)
                throw new MaxDeliveryAttemptsExceededException(Id, DeliveryAttempts, MaxDeliveryAttempts);

            DeliveryAttempts++;
        }

        // 4. Record event and update state
        _events.Add(new ShipmentEvent(Id, newStatus, description, location ?? string.Empty));
        Status = newStatus;
        UpdatedAt = DateTime.UtcNow;
    }

    public void Cancel(string reason)
    {
        UpdateStatus(ShipmentStatus.Cancelled, reason, string.Empty);
    }

    public bool IsTerminal =>
        Status is ShipmentStatus.Delivered or ShipmentStatus.Cancelled;

    // Extra forward moves a courier may report. Couriers are polled, so a parcel can pass
    // through a step between two polls; rejecting the later status would strand it forever.
    private static readonly Dictionary<ShipmentStatus, ShipmentStatus[]> CarrierSkips = new()
    {
        { ShipmentStatus.Created,   [ShipmentStatus.OutForDelivery, ShipmentStatus.Failed, ShipmentStatus.Delivered] },
        { ShipmentStatus.InTransit, [ShipmentStatus.Delivered] },
        { ShipmentStatus.Failed,    [ShipmentStatus.Delivered] },
    };

    /// <summary>
    /// Applies a status reported by the courier. Follows the normal state machine, but may also
    /// skip forward over steps that were never observed. It never moves a parcel backwards.
    /// </summary>
    public void ApplyCarrierStatus(ShipmentStatus newStatus, string description, string? location)
    {
        if (IsTerminal
            || !CarrierSkips.TryGetValue(Status, out var skips)
            || !skips.Contains(newStatus))
        {
            UpdateStatus(newStatus, description, location);
            return;
        }

        // Either status implies a delivery attempt we did not see. Not capped: it already happened.
        if (newStatus is ShipmentStatus.OutForDelivery or ShipmentStatus.Delivered)
            DeliveryAttempts++;

        _events.Add(new ShipmentEvent(Id, newStatus, description, location ?? string.Empty));
        Status = newStatus;
        UpdatedAt = DateTime.UtcNow;
    }
}