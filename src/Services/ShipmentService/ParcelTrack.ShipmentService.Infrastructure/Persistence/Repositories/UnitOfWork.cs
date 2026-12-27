using Microsoft.EntityFrameworkCore;
using Npgsql;
using ParcelTrack.ShipmentService.Application.Interfaces;
using ParcelTrack.ShipmentService.Domain.Entities;
using ParcelTrack.ShipmentService.Domain.Exceptions;

namespace ParcelTrack.ShipmentService.Infrastructure.Persistence.Repositories;

public sealed class UnitOfWork(ShipmentDbContext context) : IUnitOfWork
{
    public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await context.SaveChangesAsync(cancellationToken);
        }
        // Tracking numbers are unique across tenants, but the handler's duplicate check only sees
        // its own tenant. The index is what catches the rest, including concurrent creates.
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "ix_shipments_tracking_number"
        })
        {
            var trackingNumber = context.ChangeTracker.Entries<Shipment>()
                .First(e => e.State == EntityState.Added).Entity.TrackingNumber;
            throw new DuplicateTrackingNumberException(trackingNumber);
        }
    }
}
