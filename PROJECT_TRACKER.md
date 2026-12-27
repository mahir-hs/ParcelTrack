# ParcelTrack — Project Tracker

> Last updated: 2026-12-27
> Active branch: `fix/outbox-and-idempotency-tenant` (to be merged into `develop`)
>
> **Status:** fix plan B1–B7 is code complete and tested; the full Docker stack is not yet proven end to end.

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
| ShipmentService (Domain + Application + Infrastructure + API) | ✅ Built |
| NotificationService (Application + Worker) | ✅ Built |
| TrackingService (Domain + Application + Infrastructure + Worker) | ✅ Built |
| WebhookDispatchService (Worker + subscription API) | ✅ Built |
| Gateway (YARP + rate limiting + Serilog + OTel) | ✅ Built |
| Shared.Contracts (Kafka topics + events) | ✅ Complete |
| Shared.Messaging (Kafka consumer loop, dead-lettering) | ✅ Complete |
| Shared.Common (ApiErrorResponse + PagedResult<T>) | ✅ Complete |

### Public surface

| Route | Service |
|---|---|
| `POST/GET/PUT/DELETE /v1/shipments…` (create, get, paged list, status update, cancel, events) | ShipmentService |
| `GET /v1/track/{trackingNumber}` (public, anonymous) | ShipmentService |
| `GET/POST/DELETE /v1/webhooks` | WebhookDispatchService |
| `/health` | Gateway, ShipmentService, all workers |

All three route groups are proxied through the YARP gateway (`shipment-cluster`, `webhook-cluster`); rate limiting = fixed window, 100 req/min per IP.

---

## Cross-Cutting Concerns

| Concern | Status |
|---|---|
| Serilog structured logging — all services | ✅ Done |
| OpenTelemetry tracing — all services | ✅ Done (console exporter only — no collector/backend yet) |
| Health checks — all services | ✅ Done |
| Keycloak JWT auth | ✅ Active on ShipmentService + WebhookDispatchService (`[Authorize]`, `tenantId` claim) |
| Multi-tenant query filter | ✅ Active (`HasQueryFilter` on `Shipment`) |
| Rate limiting — Gateway | ✅ Per IP, including `/v1/track` |
| Kafka end-to-end | ✅ Outbox → Kafka → ShipmentService consumer covered by an integration test; the three workers only by unit tests |
| Redis idempotency (`X-Idempotency-Key` on shipment create) | ✅ Done — key scoped by tenant |
| Outbox dead-lettering (`MaxAttempts = 5`) | ✅ Done |
| Webhook HMAC signing + retry | ✅ Done |
| Carrier integration — Pathao | ✅ Adapter done (OAuth2, status mapping, Polly retry/breaker/timeout), verified against live sandbox |
| Carrier integration — Steadfast, Redx | ❌ Not started — need merchant credentials |
| Carrier polling worker | ✅ Done — 30s cycle, 50/carrier, fair oldest-polled-first ordering, publishes only on change |
| Carrier webhook receive endpoints | ✅ Done — `POST /webhooks/pathao`, constant-time shared-secret check |
| Courier observations → authoritative shipment | ✅ Done — separate `carrier.status.observed` topic, validated through the state machine, rejections logged not thrown |
| Tenant context outside an HTTP request | ✅ Done — `ITenantContextSetter`, scoped, set per Kafka message |
| EF Core migrations | ✅ Shipment, Tracking, Webhook all have initial migrations |
| Dockerfiles + compose `app` profile | ⚠️ Configuration fixed (B4, B7); full stack not yet run |

---

## Tests

| Project | Tests | Status |
|---|---|---|
| ShipmentService.UnitTests | 92 | ✅ Domain + all 5 handlers |
| ShipmentService.IntegrationTests | 15 | ✅ Testcontainers + real Postgres and Kafka, runs in CI |
| NotificationService.UnitTests | 17 | ✅ Both handlers |
| TrackingService.UnitTests | 110 | ✅ Domain, handlers, Pathao adapter + token provider + status mapper |
| WebhookDispatchService.UnitTests | 58 | ✅ Domain, dispatch handler, URL guard, Kafka consumer loop |

**Verified 2026-12-27:** solution builds with 0 warnings; all 277 unit tests and 15 integration tests pass locally.

---

## Fix plan — code complete

All on `fix/outbox-and-idempotency-tenant`.

- [x] **B1** — Outbox publishes inside the EF execution strategy.
- [x] **B2** — Idempotency key scoped by tenant.
- [x] **B3** — Courier updates may skip forward over missed steps (manual API stays strict). A status is recorded only after it is published, so failed publishes are retried.
- [x] **B4** — Token issuer and metadata address configured separately, so containers accept tokens issued for the public Keycloak URL. *Not yet run in Docker.*
- [x] **B5** — Tracking number owned by another tenant returns 409; bad paging returns 400; constraint names aligned and startup migration back on. Any user in a tenant can cancel: intentional since `bff37a0`, left as is.
- [x] **B6** — Consumers retry 5 times, then dead-letter (`notification.failed`, `webhook.failed`, `tracking.failed`, `carrier.status.failed`). Replays do not duplicate tracking records or webhook deliveries. A Kafka outage no longer uses up outbox attempts.
- [x] **B7** — Unsigned carrier webhooks rejected outside Development; webhook targets on private networks blocked; rate limit per IP (the gateway does not validate tokens, so a tenant claim could be faked) and applied to `/v1/track`; compose gateway routes added. *Rate limit and compose routes not yet run.*
- [x] Integration test: API → outbox → Kafka → consumer → shipment.
- [x] `TrackingControllerTests` re-enabled.

### Still to prove
- [ ] Run the whole Docker stack: log in through Keycloak, create a shipment through the gateway, follow it to a webhook delivery.
- [ ] Take a Pathao sandbox parcel from creation to delivered.

---

## Pathao

Adapter, token refresh, status mapping, polling and webhook endpoint are built and unit tested. Not proven end to end. Before going live:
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

- [x] Merge `docs/manual-testing`.
- [x] Vulnerable packages updated.
- [x] Redundant package refs removed.
- [ ] Secrets — `appsettings*.json` are tracked with local dev passwords; move to env vars or user-secrets.
- [ ] OTel exporter is console only; wire OTLP → Jaeger/Tempo.
- [ ] Prune stale remote branches.
- **Decision kept:** last-known status lives in the `tracked_shipments` table rather than Redis (plan §3.4). Revisit only if poll volume makes the DB read hurt.

Done since the last update: CI merged and green, README and `.env.example` written, `develop` merged to `main`.
