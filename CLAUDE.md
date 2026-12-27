# ParcelTrack — Claude Code Context

## Project Overview

**ParcelTrack** is a .NET 10 microservices platform for parcel shipment tracking. It follows Clean Architecture with CQRS (no MediatR — handlers are injected directly as Scoped services), Domain-Driven Design, and an Outbox pattern for reliable event publishing to Kafka.

## Solution Structure

```
src/
  Gateway/
    ParcelTrack.Gateway/                    # YARP API Gateway
  Services/
    ShipmentService/                        # Most active service
      ParcelTrack.ShipmentService.API/      # Controllers, middleware, DI extensions, Program.cs
      ParcelTrack.ShipmentService.Application/  # Commands, queries, handlers, DTOs, interfaces
      ParcelTrack.ShipmentService.Domain/   # Entities, enums, domain exceptions
      ParcelTrack.ShipmentService.Infrastructure/  # EF Core, Kafka, Outbox, repositories
    NotificationService/
      ParcelTrack.NotificationService.Application/
      ParcelTrack.NotificationService.Worker/
    TrackingService/
      ParcelTrack.TrackingService.Domain/
      ParcelTrack.TrackingService.Application/
      ParcelTrack.TrackingService.Infrastructure/
      ParcelTrack.TrackingService.Worker/
    WebhookDispatchService/
      ParcelTrack.WebhookDispatchService.Worker/   # Single project: Domain + Infrastructure + Controllers + Worker
  Shared/
    ParcelTrack.Shared.Common/
    ParcelTrack.Shared.Contracts/           # Shared event contracts (cross-service)
    ParcelTrack.Shared.Messaging/           # KafkaConsumerLoop (retry, then dead-letter), used by all four consumers
tests/
  ShipmentService/
    ParcelTrack.ShipmentService.UnitTests/
    ParcelTrack.ShipmentService.IntegrationTests/  # Hits real DB — never mock DB here
  NotificationService/
    ParcelTrack.NotificationService.UnitTests/
  TrackingService/
    ParcelTrack.TrackingService.UnitTests/
  WebhookDispatchService/
    ParcelTrack.WebhookDispatchService.UnitTests/
```

## Architecture Patterns

- **Clean Architecture**: Domain → Application → Infrastructure → API. Dependencies only point inward.
- **CQRS (no MediatR)**: Commands and Queries in `Application/Commands/` and `Application/Queries/`. Handlers in `Application/Handler/`, registered as Scoped in `DependencyInjection.cs`, injected directly into controllers.
- **Outbox Pattern**: Handlers call `IEventProducer` → `OutboxEventProducer` writes to `OutboxMessages` table. `OutboxProcessor` background service reads and publishes to Kafka. `IKafkaProducer` is live (registered as Singleton in `MessagingExtensions`) — while Kafka is down, messages wait without using up attempts; any other failure dead-letters after `OutboxMessage.MaxAttempts` (5).
- **Multi-tenancy**: `ITenantContext` resolves `TenantId` and `UserId` from JWT claims (`tenantId` claim + `NameIdentifier`). Global query filter on `Shipment` scopes all EF queries to the current tenant — active in `ShipmentDbContext`. WebhookDispatchService has its own `ITenantContext`/`TenantContext` pair.
- **DI conventions**: Each layer has its own `DependencyInjection.cs` with an extension method. `Program.cs` is clean — calls `AddApplication()`, `AddInfrastructure()`, `AddApiServices()`, then `UseApiPipelineAsync()`.

## Tech Stack

| Concern | Technology |
|---|---|
| Runtime | .NET 10 |
| Web framework | ASP.NET Core (controller-based) |
| ORM | EF Core 10 + Npgsql + `UseSnakeCaseNamingConvention()` |
| Database | PostgreSQL — native Windows install (NOT Docker) |
| Messaging | Confluent.Kafka 2.13 (KRaft, no Zookeeper) |
| Cache | Redis 7 (Alpine, Docker) |
| Auth | Keycloak 24 (JWT Bearer, `parceltrack` realm) — active on ShipmentService and WebhookDispatchService |
| Mapping | Mapster (`MappingConfig.Configure()` called on startup) |
| API docs | Scalar (served at `/`) |
| Entity config | `IEntityTypeConfiguration<T>`, applied via `ApplyConfigurationsFromAssembly` |

## Local Infrastructure (Docker Compose)

PostgreSQL runs **natively on Windows**. Redis, Kafka, and Keycloak run in Docker.

```powershell
# Messaging profile — Redis + Kafka
docker-compose --profile messaging up -d

# Full stack — adds Keycloak
docker-compose --profile messaging --profile auth up -d

# App services (gateway, shipment-api, notification/tracking/webhook workers)
docker-compose --profile messaging --profile auth --profile app up -d
```

**Required PostgreSQL databases** (create manually in DBeaver or psql):
```sql
CREATE DATABASE parceltrack_shipment;
CREATE DATABASE parceltrack_notification;
CREATE DATABASE parceltrack_tracking;
CREATE DATABASE parceltrack_webhook;
CREATE DATABASE parceltrack_keycloak;
```

**Required `.env` file** at repo root (not committed):
```
REDIS_PASSWORD=
POSTGRES_USER=
POSTGRES_PASSWORD=
KEYCLOAK_ADMIN_USER=
KEYCLOAK_ADMIN_PASSWORD=
KAFKA_CLUSTER_ID=
```

## Running the ShipmentService API

```powershell
dotnet run --project src/Services/ShipmentService/ParcelTrack.ShipmentService.API
```

- HTTP:  `http://localhost:5068`
- HTTPS: `https://localhost:7177`
- Scalar UI: `http://localhost:5068/`

Connection string key: `ConnectionStrings:ShipmentDb` (set in `appsettings.Development.json`, not committed).

## EF Core Migrations (ShipmentService)

```powershell
dotnet ef migrations add <Name> `
  --project src/Services/ShipmentService/ParcelTrack.ShipmentService.Infrastructure `
  --startup-project src/Services/ShipmentService/ParcelTrack.ShipmentService.API

dotnet ef database update `
  --project src/Services/ShipmentService/ParcelTrack.ShipmentService.Infrastructure `
  --startup-project src/Services/ShipmentService/ParcelTrack.ShipmentService.API
```

Migrations assembly is the Infrastructure project; `ShipmentDbContextFactory` provides design-time context.

## Running Tests

```powershell
# Unit tests
dotnet test tests/ShipmentService/ParcelTrack.ShipmentService.UnitTests
dotnet test tests/NotificationService/ParcelTrack.NotificationService.UnitTests
dotnet test tests/TrackingService/ParcelTrack.TrackingService.UnitTests
dotnet test tests/WebhookDispatchService/ParcelTrack.WebhookDispatchService.UnitTests

# Integration tests — requires Docker (Testcontainers starts PostgreSQL and Kafka)
dotnet test tests/ShipmentService/ParcelTrack.ShipmentService.IntegrationTests
```

**Never mock the database in integration tests.** They must hit a real PostgreSQL instance.

## Domain Rules (ShipmentService)

- `Shipment` is created via `Shipment.Create(...)` factory — never via constructor.
- Status transitions are enforced by `AllowedTransitions` state machine in the entity. Never set `Status` directly.
- `MaxDeliveryAttempts = 3` — `OutForDelivery` transitions increment `DeliveryAttempts`; exceeding the max throws `MaxDeliveryAttemptsExceededException`.
- Courier updates go through `ApplyCarrierStatus`, which may skip forward over missed steps (e.g. `Created → Delivered`); the manual API stays strict.
- Any user in a tenant may cancel its shipments (intentional, `bff37a0`).
- Terminal states: `Delivered`, `Cancelled` — no further transitions allowed.
- Domain exceptions all inherit `DomainException` (not `Exception`).
- `BuyerEmail` is nullable — B2B tenants may omit it.
- `TenantId` and `UserId` always come from JWT (`ITenantContext`) — never from request body.

## Key Conventions

- Handlers are plain Scoped classes — no `IRequestHandler<,>` interface, no pipeline behaviors.
- EF column names use snake_case (`UseSnakeCaseNamingConvention`).
- Entity configs live in `Infrastructure/Persistence/Configurations/` as `IEntityTypeConfiguration<T>`.
- Each new service follows the same 4-layer structure (Domain / Application / Infrastructure / API or Worker).
- `[Authorize]` and `ITenantContext` are active (`ShipmentsController`, `WebhooksController`). Requests need a Keycloak JWT carrying a `tenantId` claim.
- ShipmentService, Tracking and Webhook workers all call `MigrateAsync()` on startup.
- Commit style: Conventional Commits — `feat:`, `fix:`, `chore:`, `refactor:`, `update:`.
- Never commit real secrets. Note: `appsettings.json` and `appsettings.Development.json` **are currently tracked in git** and contain local dev credentials (`Password=admin`) — fine for localhost, must be replaced with env vars/secret store before any deployment.

## Active Work

Branch: `fix/outbox-and-idempotency-tenant` holds the finished fix plan (B1–B7), to be merged into `develop`. The full Docker stack has **not** been run end to end since. See `PROJECT_TRACKER.md`.

Build requires the **.NET 10 SDK** (10.0.400 installed); the solution file is `ParcelTrack.slnx`. Note: the Bash tool's environment resolves `dotnet` to SDK 8.0.415 and cannot parse `.slnx` — **run `dotnet build`/`dotnet test` through PowerShell**.
