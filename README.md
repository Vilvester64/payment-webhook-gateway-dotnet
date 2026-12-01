# Payment & Webhook Gateway Service

![DevSecOps CI](https://github.com/Vilvester64/Payment & Webhook Gateway Service/actions/workflows/devsecops.yml/badge.svg)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![C#](https://img.shields.io/badge/C%23-13.0-239120?logo=csharp&logoColor=white)](https://learn.microsoft.com/en-us/dotnet/csharp/)
[![EF Core](https://img.shields.io/badge/EF%20Core-10.0-512BD4?logo=dotnet&logoColor=white)](https://learn.microsoft.com/en-us/ef/core/)
[![SQLite](https://img.shields.io/badge/Database-SQLite-003B57?logo=sqlite&logoColor=white)](https://www.sqlite.org/)
[![Polly](https://img.shields.io/badge/Resilience-Polly%20v8-blue)](https://www.pollydocs.org/)
[![Distributed Cache](https://img.shields.io/badge/Cache-Redis%20%7C%20Memory-DC382D?logo=redis&logoColor=white)](https://redis.io/)
[![Serilog](https://img.shields.io/badge/Logging-Serilog-green)](https://serilog.net/)

> Resilient, cryptographically verified Payment & Webhook Gateway built with **.NET 10 Minimal APIs**, **Polly v8** resilience pipelines, **atomic idempotency**, and **EF Core + SQLite** persistent audit trailing & Dead-Letter Queue (DLQ).

---

## Executive Overview

In distributed commerce systems, payment initiation and asynchronous webhook callbacks are the most failure-prone touchpoints:

- Network retries can cause duplicate payment requests and **double charges**.
- Unverified webhook endpoints are vulnerable to **payload spoofing** and **replay attacks**.
- Downstream service outages can drop critical payment settlement events.

The **Payment & Webhook Gateway Service** acts as a lightweight, fault-tolerant mediation tier. It enforces strict idempotency, verifies incoming webhooks in constant time using HMAC-SHA256, forwards events through a Polly resilience pipeline, and persists every webhook lifecycle state (`Pending` -> `Delivered` / `FailedDlq`) to SQLite for full auditability and manual replay.

---

## Key Engineering Highlights

- **Persistent Webhook Audit Trail (v1.1)**: Every verified webhook is persisted to SQLite (`WebhookEvents` table via EF Core) before forwarding, tracking `Status` (`Pending`, `Delivered`, `FailedDlq`), `AttemptCount`, `LastError`, `LastAttemptAt`, and `DeliveredAt`.
- **Automatic Dead-Letter Queue (DLQ) Fallback (v1.1)**: When downstream delivery fails after Polly retries or circuit-breaker trips, the gateway persists the raw payload as `FailedDlq` and returns `202 Accepted` (`queued_dlq`) to the payment provider so upstream providers do not endlessly retry.
- **Manual DLQ Replay API (v1.1)**: Operators can inspect failed events via `GET /api/v1/webhooks/dlq` and replay them on demand via `POST /api/v1/webhooks/dlq/{eventId}/retry`.
- **Atomic Idempotency (`X-Idempotency-Key` / `EventId`)**: Prevents double-processing and race conditions (`409 Conflict` for concurrent in-flight requests or key reuse with a different payload), replaying cached responses with `X-Idempotent-Replayed: true`.
- **Timing-Safe HMAC-SHA256 Verification**: Buffers the raw request stream before model binding and verifies `X-Webhook-Signature` (`sha256=<hex>`) using `CryptographicOperations.FixedTimeEquals`, alongside optional `X-Webhook-Timestamp` drift validation.
- **Polly v8 Resilience Pipelines**: Wraps downstream HTTP calls in an outermost total timeout, exponential backoff + jitter retries (429/5xx/timeouts), per-attempt timeout, and a circuit breaker.
- **Zero-Dependency Local Execution**: Runs out-of-the-box without Docker using the in-memory idempotency store and auto-created SQLite (`gateway_audit.db`), with a single flag (`UseRedis: true`) to switch to Redis.

---

## Architecture & Request Lifecycle

```mermaid
graph TD
    Client["Client / E-Commerce App"] -->|POST /api/v1/payments| ApiFilter["ApiKeyFilter + Rate Limiter + IdempotencyFilter"]
    ApiFilter --> PaySvc["PaymentService"]

    Provider["Payment Provider (PSP)"] -->|POST /api/v1/webhooks/payment-callback| SigFilter["WebhookSignatureFilter (HMAC-SHA256)"]
    SigFilter --> HookIdem["IdempotencyFilter (EventId)"]
    HookIdem --> AuditPending["SQLite: Persist WebhookEventRecord (Pending)"]
    AuditPending --> Polly["Polly Resilience HttpClient (Timeout -> Retry -> Circuit Breaker)"]

    Polly -->|2xx Success| Downstream["Downstream Order Service"]
    Polly -->|2xx Success| AuditDelivered["SQLite: Update Status = Delivered (200 OK)"]

    Polly -->|Retries Exhausted / Circuit Open| AuditDlq["SQLite: Update Status = FailedDlq (202 Accepted)"]
    AuditDlq --> DlqApi["DLQ Management API (GET /dlq, POST /dlq/{eventId}/retry)"]
    DlqApi -->|Manual Replay| Polly
```

---

## API Endpoints Reference

| Method | Path                                   | Required Headers                       | Description                                                                                                                                         |
| :----- | :------------------------------------- | :------------------------------------- | :-------------------------------------------------------------------------------------------------------------------------------------------------- |
| `GET`  | `/health`                              | None                                   | Root dependency-aware health check (idempotency store reachability).                                                                                |
| `GET`  | `/api/v1/health`                       | None                                   | Returns service health status, active cache mode (`Memory` or `Redis`), and timestamp.                                                              |
| `POST` | `/api/v1/payments`                     | `X-Api-Key`, `X-Idempotency-Key`       | Creates a payment intent (`201 Created`) with atomic idempotency & rate limiting.                                                                   |
| `GET`  | `/api/v1/payments/{transactionId}`     | `X-Api-Key`                            | Retrieves a stored payment intent by `transactionId` (`200 OK` or `404 Not Found`).                                                                 |
| `POST` | `/api/v1/webhooks/payment-callback`    | `X-Webhook-Signature` (`sha256=<hex>`) | Verifies HMAC-SHA256 signature, deduplicates by `EventId`, audits to SQLite, and forwards downstream (`200 OK` or `202 Accepted` if queued to DLQ). |
| `GET`  | `/api/v1/webhooks/dlq`                 | None                                   | Lists all webhook events with status `FailedDlq` ordered by `CreatedAt` descending.                                                                 |
| `POST` | `/api/v1/webhooks/dlq/{eventId}/retry` | None                                   | Replays a `FailedDlq` event's `RawPayload` downstream (`200 OK`, `400`, `404`, or `502`).                                                           |

---

## Configuration Guide (`appsettings.json`)

The gateway binds `GatewaySettings` via `IOptions<GatewaySettings>` with startup DataAnnotations validation:

| Key                                | Default (`appsettings.json` / Dev)             | Description                                                                             |
| :--------------------------------- | :--------------------------------------------- | :-------------------------------------------------------------------------------------- |
| `WebhookSecretKey`                 | `""` (Dev: `whsec_test_secret_key_2026`)       | Shared HMAC-SHA256 secret for verifying `X-Webhook-Signature`. Min 16 chars.            |
| `ApiKey`                           | `""` (Dev: `dev_api_key_2026_payment_gateway`) | API key required in `X-Api-Key` for `/api/v1/payments`. Min 16 chars.                   |
| `IdempotencyTtlMinutes`            | `1440` (24 hours)                              | Cache TTL for completed idempotency records.                                            |
| `IdempotencyLockTtlSeconds`        | `60`                                           | Atomic in-flight lock TTL to prevent concurrent duplicate execution.                    |
| `DownstreamOrderServiceUrl`        | `https://httpbin.org/post`                     | Target URL where verified webhooks are forwarded.                                       |
| `SqliteConnectionString`           | `Data Source=gateway_audit.db`                 | EF Core SQLite connection string for audit & DLQ persistence.                           |
| `UseRedis`                         | `false`                                        | When `false`, uses `InMemoryIdempotencyStore` (no Docker needed). Set `true` for Redis. |
| `RedisConnectionString`            | `localhost:6379`                               | Redis connection string when `UseRedis` is `true`.                                      |
| `MaxWebhookPayloadBytes`           | `1048576` (1 MB)                               | Maximum allowed webhook request body size.                                              |
| `WebhookTimestampToleranceSeconds` | `300` (5 minutes)                              | Allowed clock drift when `X-Webhook-Timestamp` header is provided.                      |

> **Zero-Docker Local Mode**: Out of the box, `UseRedis: false` uses in-memory idempotency and SQLite automatically creates `gateway_audit.db` on startup via `Database.EnsureCreatedAsync()`. In production, supply `GatewaySettings__WebhookSecretKey` and `GatewaySettings__ApiKey` via environment variables or a secret manager.

---

## Step-by-Step Operational & Testing Guide

### 1. Prerequisites & Running Locally

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

```bash
# Restore dependencies
dotnet restore

# Run the API (starts at http://localhost:5076)
dotnet run --project PaymentGateway.Api

# Run all unit and integration tests
dotnet test
```

### 2. Testing with `gateway-tests.http` (VS Code REST Client)

Open `PaymentGateway.Api/gateway-tests.http` in VS Code (with the **REST Client** extension) or Visual Studio:

1. Run **1.1 / 1.2** to verify `/health` and `/api/v1/health`.
2. Run **2.1** (`POST /api/v1/payments`) to create a payment (`201 Created`), then run **2.2** with the same `X-Idempotency-Key` to verify replay (`X-Idempotent-Replayed: true`).
3. Run **3.1** (`POST /api/v1/webhooks/payment-callback`) with the precomputed HMAC-SHA256 signature, then **3.2** to verify `EventId` deduplication, and **3.3 / 3.4** to verify `401 Unauthorized` rejection.
4. Run **4.1 / 4.2** to inspect and replay DLQ events.

### 3. Simulating DLQ Failure & Manual Replay

Follow these 3 steps in PowerShell to test end-to-end DLQ recovery:

1. **Start the API pointing to an unreachable downstream port** (`http://localhost:5999/unreachable`):
   ```powershell
   $env:GatewaySettings__DownstreamOrderServiceUrl = "http://localhost:5999/unreachable"
   dotnet run --project PaymentGateway.Api
   ```
2. **Send a valid signed webhook** (returns `202 Accepted` with `status: "queued_dlq"` after Polly retries exhaust) and **inspect the DLQ**:

   ```powershell
   $secret = "whsec_test_secret_key_2026"
   $body = '{"eventId":"evt_dlq_demo_001","eventType":"payment.settled","transactionId":"TXN-999","orderId":"ORD-999","status":"SETTLED","grossAmount":150000.00,"timestamp":"2026-11-14T12:00:00+00:00"}'
   $hmac = New-Object System.Security.Cryptography.HMACSHA256
   $hmac.Key = [System.Text.Encoding]::UTF8.GetBytes($secret)
   $sig = [BitConverter]::ToString($hmac.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($body))).Replace("-","").ToLower()

   Invoke-WebRequest -Uri "http://localhost:5076/api/v1/webhooks/payment-callback" -Method Post -Body $body -ContentType "application/json" -Headers @{ "X-Webhook-Signature" = "sha256=$sig" }
   Invoke-RestMethod -Uri "http://localhost:5076/api/v1/webhooks/dlq" -Method Get
   ```

3. **Restore the downstream URL**, restart the API, and **replay the event**:
   ```powershell
   Remove-Item Env:GatewaySettings__DownstreamOrderServiceUrl
   dotnet run --project PaymentGateway.Api
   # In a second terminal:
   Invoke-RestMethod -Uri "http://localhost:5076/api/v1/webhooks/dlq/evt_dlq_demo_001/retry" -Method Post
   ```

---

## Directory Structure

```
PaymentWebhookGateway/
├── PaymentGateway.Api/
│   ├── Configuration/       # GatewaySettings & ResilienceSettings (Options pattern)
│   ├── Data/                # GatewayDbContext (EF Core + SQLite)
│   ├── Endpoints/           # Minimal API route definitions & DLQ endpoints
│   ├── Filters/             # ApiKeyFilter, IdempotencyFilter & WebhookSignatureFilter
│   ├── Health/              # Idempotency store health check
│   ├── Middleware/          # CorrelationIdMiddleware
│   ├── Models/              # DTOs, PaymentModels & WebhookEventRecord
│   ├── Services/            # PaymentService, DownstreamNotificationService & WebhookAuditService
│   ├── Program.cs           # DI, Polly resilience pipeline, SQLite EnsureCreated & Serilog
│   ├── appsettings.json     # Configuration defaults
│   └── gateway-tests.http   # Runnable REST Client test scenarios
├── PaymentGateway.Tests/    # xUnit unit, filter, SQLite in-memory & WebApplicationFactory tests
└── README.md
```

---

## Changelog

- **v1.1** — Added EF Core + SQLite persistent webhook audit trail (`WebhookEvents`), automatic Dead-Letter Queue (`FailedDlq`) fallback on downstream failure (`202 Accepted`), manual DLQ inspection/replay endpoints (`GET /api/v1/webhooks/dlq`, `POST /api/v1/webhooks/dlq/{eventId}/retry`), and SQLite in-memory tests.
- **v1.0** — Initial release with .NET 10 Minimal APIs, timing-safe HMAC-SHA256 webhook verification, atomic idempotency (`InMemory` / `Redis`), API key authentication, fixed-window rate limiting, Polly v8 resilience pipelines, and Serilog structured logging.
