# ParcelTrack — Project Tracker

> Last updated: 2026-12-27 (code review of `develop` at `10eaf2f`)
> Active branch: `develop` (level with `origin/main`)
>
> **Status: NOT done.** All services are built, but no shipment event reaches Kafka (B1). **Resume at "Fix plan" below.** Nothing in it has been started.

---

## What this project is building

A **multi-tenant SaaS parcel tracking backend** — the infrastructure layer that powers shipment visibility for logistics companies or e-commerce platforms.

**End-to-end flow:**
```
Client (tenant) → Gateway → ShipmentService API
                                  ↓ (Outbox → Kafka)
                          ┌───────┼───────────────┐
                  TrackingService  NotificationService  WebhookDispatchService
                  (event log)      (email to buyer)     (webhooks to tenant)
```

---

## Overall Progress

| Service / Layer | Status |
|---|---|
| ShipmentService (Domain + Application + Infrastructure + API) | ⚠️ Built — B1, B2, B5 |
| NotificationService (Application + Worker) | ⚠️ Built — gets no events (B1), drops failures (B6) |
| TrackingService (Domain + Application + Infrastructure + Worker) | ⚠️ Built — gets no events (B1), parcels can stick (B3) |
| WebhookDispatchService (Worker + subscription API) | ⚠️ Built — gets no events (B1), drops failures (B6) |
| Gateway (YARP + rate limiting + Serilog + OTel) | ⚠️ Built — B7 |
| Shared.Contracts (Kafka topics + events) | ✅ Complete |
| Shared.Common (ApiErrorResponse + PagedResult<T>) | ✅ Complete |

### Public surface

| Route | Service |
|---|---|
| `POST/GET/PUT/DELETE /v1/shipments…` (create, get, paged list, status update, cancel, events) | ShipmentService |
| `GET /v1/track/{trackingNumber}` (public, anonymous) | ShipmentService |
| `GET/POST/DELETE /v1/webhooks` | WebhookDispatchService |
| `/health` | Gateway, ShipmentService, all workers |

All three route groups are proxied through the YARP gateway (`shipment-cluster`, `webhook-cluster`); rate limiting = fixed window 100 req/min.

---

## Cross-Cutting Concerns

| Concern | Status |
|---|---|
| Serilog structured logging — all services | ✅ Done |
| OpenTelemetry tracing — all services | ✅ Done (console exporter only — no collector/backend yet) |
| Health checks — all services | ✅ Done |
| Keycloak JWT auth | ✅ Active on ShipmentService + WebhookDispatchService (`[Authorize]`, `tenantId` claim) |
| Multi-tenant query filter | ✅ Active (`HasQueryFilter` on `Shipment`) |
| Rate limiting — Gateway | ⚠️ One limit shared by all callers; `/v1/track` has none (B7) |
| Kafka end-to-end (Outbox → producer → 3 consumers) | ❌ Broken — outbox publishes nothing (B1) |
| Redis idempotency (`X-Idempotency-Key` on shipment create) | ❌ Leaks across tenants (B2) |
| Outbox dead-lettering (`MaxAttempts = 5`) | ✅ Done |
| Webhook HMAC signing + retry | ✅ Done |
| Carrier integration — Pathao | ✅ Adapter done (OAuth2, status mapping, Polly retry/breaker/timeout), verified against live sandbox |
| Carrier integration — Steadfast, Redx | ❌ Not started — need merchant credentials |
| Carrier polling worker | ✅ Done — 30s cycle, 50/carrier, fair oldest-polled-first ordering, publishes only on change |
| Carrier webhook receive endpoints | ✅ Done — `POST /webhooks/pathao`, constant-time shared-secret check |
| Courier observations → authoritative shipment | ✅ Done — separate `carrier.status.observed` topic, validated through the state machine, rejections logged not thrown |
| Tenant context outside an HTTP request | ✅ Done — `ITenantContextSetter`, scoped, set per Kafka message |
| EF Core migrations | ✅ Shipment, Tracking, Webhook all have initial migrations |
| Dockerfiles + compose `app` profile | ⚠️ 5 images build; the stack does not work together (B4, B7) |

---

## Tests

| Project | Tests | Status |
|---|---|---|
| ShipmentService.UnitTests | 86 | ✅ Domain + all 5 handlers |
| ShipmentService.IntegrationTests | 5 | ✅ Testcontainers + real Postgres, runs in CI; the `TrackingControllerTests` are commented out |
| NotificationService.UnitTests | 17 | ✅ Both handlers |
| TrackingService.UnitTests | 109 | ✅ Domain, handlers, Pathao adapter + token provider + status mapper |
| WebhookDispatchService.UnitTests | 35 | ✅ Domain + dispatch handler |

**Verified 2026-12-27:** solution builds with 0 errors; all 247 unit tests pass. Integration tests not run locally (Docker was off); last CI run on `develop` (2026-09-03) was green for unit, integration and Docker build jobs. No test covers outbox → Kafka.

---

## Fix plan (do in this order)

Work on a new branch off `develop`. Each fix needs a test. "Confirmed" = reproduced by running the real code against a temporary PostgreSQL 18; "read" = found by reading the code.

### 1. Critical
- [ ] **B1 — Outbox publishes nothing** (confirmed: 0 of 2 messages sent). `OutboxProcessor.cs:71` calls `BeginTransactionAsync` while `PersistenceExtensions.cs:25` sets `EnableRetryOnFailure`, so EF throws. Run the batch inside `Database.CreateExecutionStrategy().ExecuteAsync(...)`; clear the change tracker on retry.
- [ ] **B2 — Tenant data leak** (confirmed). The idempotency key in `CreateShipmentCommandHandler` has no tenant in it: tenant B reusing A's key got A's shipment and buyer email. Put `TenantId` in the cache key.

### 2. Lost updates
- [ ] **B3 — Parcels stick forever** (confirmed), two causes:
  - Polling misses `OutForDelivery`, `ShipmentService` rejects `InTransit → Delivered`, but `TrackedShipment` is already inactive. Decide how courier observations may skip intermediate states.
  - `CarrierObservationApplier` changes the status before publishing, and `CarrierPollingService` saves even when the publish failed, so the update is never retried.
- [ ] **B6 — Failed Kafka messages are skipped** (read). After an exception the consumers move on, and the next commit passes the failed offset. Affects all four consumers. Add bounded retry, then publish to `notification.failed` / `webhook.failed` (neither is ever written to today). Make handlers safe to replay.

### 3. Docker and security
- [ ] **B4 — Login fails in Docker** (HTTPS error confirmed). Production requires an HTTPS Keycloak authority, but `shipment-api` falls back to `http://localhost:8180` and `webhook-worker` gets `http://keycloak:8080`. Also check that the token issuer matches the authority.
- [ ] **B7 — Security and Docker gaps** (read):
  - `CarrierWebhooksController` accepts unverified calls when no secret is set; reject outside Development.
  - `UnitOfWork` prints tracked entities, including buyer emails, to the console; remove.
  - Rate limit is global; partition by tenant/IP and cover `/v1/track`.
  - Compose gateway only overrides `shipment-cluster`; add `webhook-cluster` and `tracking-cluster`.
  - Webhook `TargetUrl` accepts any absolute URL, including internal addresses (SSRF).

### 4. Smaller API bugs
- [ ] **B5** — (confirmed) any user in a tenant can cancel another user's shipment (`RequestingUserId` is never checked); a tracking number owned by another tenant returns 500 instead of 409; `MigrateAsync` throws on model drift because `ShipmentDbContextFactory` lacks `UseSnakeCaseNamingConvention()` (key/constraint names only). Fix the factory, add a migration, then settle the commented-out startup migration.
- [ ] `GET /v1/shipments` does not validate `page` / `pageSize` (read).

### 5. Prove it
- [ ] Integration test following a shipment through outbox → Kafka → consumer.
- [ ] Re-enable `TrackingControllerTests`.
- [ ] Take a Pathao sandbox parcel from creation to delivered.

**Needs from Mahir:** Docker Desktop running for the Kafka and integration tests.

---

## Pathao

Adapter, token refresh, status mapping, polling and webhook endpoint are built and unit tested. Not working end to end: B1 means parcels are never registered for polling, and B3 can strand them. Before going live:
- [ ] Check the `X-Pathao-Signature` header name against Pathao's merchant docs.
- [ ] Set `PATHAO_WEBHOOK_SECRET`.
- [ ] Add production credentials and set `POLLING_ENABLED=true`.

---

## Planned features not built (after the fix plan)

- [ ] Steadfast adapter, Redx mock — the API accepts both carriers today but nothing tracks them. Real checks need merchant credentials.
- [ ] API keys, account tiers, quotas
- [ ] SignalR live notifications, preferences, history (older version with persistence on `add-notification-from-home`)
- [ ] Shareable tracking page `/track/{trackingNumber}/view`
- [ ] Webhook delivery log and redeliver endpoints
- [ ] AWS deployment (needs account and cost decision)

---

## Housekeeping

- [ ] Merge `docs/manual-testing` (3 commits: code tour, manual testing guide, Scalar URL fix).
- [ ] **Vulnerable packages** — `Microsoft.OpenApi` 2.0.0, `SSH.NET` 2025.1.0 (via Testcontainers), `System.Security.Cryptography.Pkcs` 10.0.0 (NotificationService).
- [ ] Redundant package refs (NU1510): `Microsoft.Extensions.Hosting` in Tracking and Webhook workers, `Microsoft.Extensions.Http` in Webhook worker.
- [ ] Secrets — `appsettings*.json` are tracked with local dev passwords; move to env vars or user-secrets.
- [ ] OTel exporter is console only; wire OTLP → Jaeger/Tempo.
- [ ] Prune stale remote branches.
- **Decision kept:** last-known status lives in the `tracked_shipments` table rather than Redis (plan §3.4). Revisit only if poll volume makes the DB read hurt.

Done since the last update: CI merged and green, README and `.env.example` written, `develop` merged to `main`, `.env` present locally.
