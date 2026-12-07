# MultiRent API (.NET)

[![CI](https://github.com/iligashi/multirent-api/actions/workflows/ci.yml/badge.svg)](https://github.com/iligashi/multirent-api/actions/workflows/ci.yml)
![.NET](https://img.shields.io/badge/.NET-10_LTS-512BD4?logo=dotnet&logoColor=white)
![C#](https://img.shields.io/badge/C%23-14-239120?logo=csharp&logoColor=white)
![MySQL](https://img.shields.io/badge/MySQL-8.4-4479A1?logo=mysql&logoColor=white)

ASP.NET Core backend for **[MultiRent](https://github.com/iligashi/multirent)**, a car rental
platform where many rental companies each run their own storefront, fleet and staff. It started
as the API of a single rental company's site: it replaced the original Express API one route
group at a time, without downtime, keeping its URLs, status codes, error messages and snake_case
JSON, so the Next.js frontend did not change.

**See it running:** a [3-minute highlights video](https://github.com/iligashi/multirent/releases/download/walkthrough-video/MultiRent-highlights-1080p.mp4)
and the [full 15-minute walkthrough in 4K](https://github.com/iligashi/multirent/releases/download/walkthrough-video/MultiRent-walkthrough-4K.mp4),
both narrated on demo data. The [MultiRent README](https://github.com/iligashi/multirent#engineering-highlights)
sums up the engineering.

### Where to start reading

| Topic | Decision record | Code |
|---|---|---|
| One database, many companies | [ADR 2](docs/adr/0002-pool-tenancy.md), [ADR 5](docs/adr/0005-tenant-resolution.md), [ADR 7](docs/adr/0007-tenant-aware-keys.md) | [`StorefrontEdge.cs`](src/NexoraRent.Api/Auth/StorefrontEdge.cs), [`Memberships.cs`](src/NexoraRent.Core/Tenancy/Memberships.cs), [`TenantReferences.cs`](src/NexoraRent.Infrastructure/Data/TenantReferences.cs) |
| Roles and permissions | [ADR 6](docs/adr/0006-rbac-permissions.md), [ADR 18](docs/adr/0018-staff-branch-scopes.md) | [`Permissions.cs`](src/NexoraRent.Core/Tenancy/Permissions.cs), [`TenantRoles.cs`](src/NexoraRent.Core/Tenancy/TenantRoles.cs) |
| No double bookings | [ADR 13](docs/adr/0013-booking-concurrency.md) | [`CarOccupancy.cs`](src/NexoraRent.Infrastructure/Reservations/CarOccupancy.cs) |
| Support access and audit | [ADR 9](docs/adr/0009-platform-administration-and-support-access.md) | [`PlatformEndpoints.cs`](src/NexoraRent.Api/Endpoints/PlatformEndpoints.cs), [`AdminAuditMiddleware.cs`](src/NexoraRent.Api/Http/AdminAuditMiddleware.cs) |
| Staff two-factor sign-in | [ADR 10](docs/adr/0010-staff-mfa.md), [ADR 19](docs/adr/0019-recent-sign-in-for-sensitive-actions.md) | [`StaffMfaEndpoints.cs`](src/NexoraRent.Api/Endpoints/StaffMfaEndpoints.cs) |
| Driver documents | [ADR 12](docs/adr/0012-rental-drivers-and-documents.md), [ADR 15](docs/adr/0015-private-document-storage.md) | [`AdminDriverEndpoints.cs`](src/NexoraRent.Api/Endpoints/AdminDriverEndpoints.cs), [`AdminDocumentScanEndpoints.cs`](src/NexoraRent.Api/Endpoints/AdminDocumentScanEndpoints.cs) |
| Subscription billing | [ADR 21](docs/adr/0021-subscription-billing.md), [ADR 22](docs/adr/0022-billing-documents-and-email.md) | [`BillingEndpoints.cs`](src/NexoraRent.Api/Endpoints/BillingEndpoints.cs) |
| Why Dapper, not EF Core | [ADR 1](docs/adr/0001-dapper-over-ef-core.md) | |

> **Status:** the migration is complete: every route is served here and the Express API has been
> removed. The schema migrations live in this repo. See the [migration plan](docs/migration-plan.md)
> for how it went and the [known differences](docs/migration-plan.md#known-differences-from-express)
> from Express.

## What's here

| Route group | Description |
|---|---|
| `/api/v1/cars`, `/branches` (and the older `/locations`), `/extras`, `/blog` | Public catalogue: paged and filtered car list, featured cars, car details with gallery and reviews, availability, blog |
| `/api/v1/reservations`, `/reviews` | Bookings as a guest or signed-in customer (extras, seasonal and dynamic prices), cancel, review a completed booking |
| `/api/v1/auth` | Register, login, refresh-token rotation, logout (all sessions), profile, loyalty |
| `/api/v1/contact` | Contact form |
| `/api/v1/admin/*` | Staff, manager and owner roles: dashboard and revenue, reservations (calendar, status, extensions, invoice PDF), cars and images, branches and the branches each brand offers, customers, messages, reviews, blog, pricing, loyalty, notifications, expenses, maintenance, deliveries, settings, and the company's own staff (invitations, roles, access). Every write is audited |
| `/api/v1/upload`, `POST /admin/cars/{id}/images` | Image uploads: resized WebP without metadata, stored in S3-compatible storage |
| `/api/v1/admin/reservations/{id}/drivers/{driverId}/scans` | Scans of driver documents, opt-in per company: re-encoded, kept in a private bucket (`DOCUMENT_STORAGE_BUCKET`), served only through the API with `no-store`, every read audited, deleted 90 days after the rental closes |
| `/api/health` | Database health |

## Architecture

```mermaid
flowchart LR
    Browser --> Next[Next.js on Vercel]
    Next -- "/api/v1/*, /uploads/*" --> Dotnet[ASP.NET Core API]
    Dotnet --> MySQL[(MySQL)]
    Dotnet --> Media[(S3-compatible storage)]
```

```
src/
  NexoraRent.Api/             Minimal API endpoints, JWT auth, CORS, rate limiting, error handling
  NexoraRent.Core/            Domain types and rules (booking periods, list queries), repository interfaces
  NexoraRent.Infrastructure/  Dapper + MySqlConnector repositories
tests/
  NexoraRent.UnitTests/         Domain rules
  NexoraRent.IntegrationTests/  Full HTTP tests against MySQL 8.4 in Docker (Testcontainers)
```

Design decisions are recorded in [`docs/adr`](docs/adr), starting with
[why Dapper instead of EF Core](docs/adr/0001-dapper-over-ef-core.md). The move to a
multi-tenant SaaS (tenancy, identities, permissions) is tracked in [`docs/saas`](docs/saas/README.md).

## Highlights

- **No double bookings:** bookings take a MySQL `GET_LOCK` per car and lock the car and the
  overlapping rows inside a transaction (the same lock Express took, so both could take bookings
  while they ran side by side).
- **Same validation errors:** request bodies are checked with the rules and exact messages of the
  zod schemas in Express.
- **Token compatibility:** validates the HS256 access tokens Express issues (`userId` claim,
  no clock skew) and returns the same 401 messages (`Token expired`, `Invalid token`, ...).
- **Same configuration:** reads the Express variable names (`DB_HOST`, `JWT_SECRET`,
  `CLIENT_URL`, ...), so the Express service's settings carried over unchanged.
- **Contract tests:** integration tests start a real MySQL container, load the schema and seed
  data, and assert on the exact JSON the frontend reads.
- **Parity tests (during the migration):** CI ran the real Express API next to this one on a
  seeded database and compared every response, so no ported route drifted from the original.
  They were removed with Express (see the migration plan).
- **Production basics:** request ids in `X-Request-Id`, JSON logs, per-IP rate limiting,
  credentialed CORS allow-list, non-root Docker image, warnings treated as errors.

## Run locally

Requirements: [.NET 10 SDK](https://dotnet.microsoft.com/download) and the MySQL database from the
[multirent](https://github.com/iligashi/multirent) repo (`docker compose up -d` there, which listens on `127.0.0.1:3307`).

```bash
cp .env.example .env   # same DB and JWT values as the Express API
dotnet run --project src/NexoraRent.Api
```

The API listens on `http://localhost:5080`. In development, the OpenAPI document is at
`/openapi/v1.json`.

### Database

The schema migrations live in
[`src/NexoraRent.Infrastructure/Migrations/Sql`](src/NexoraRent.Infrastructure/Migrations/Sql) and are
applied by the API itself:

```bash
dotnet run --project src/NexoraRent.Api -- migrate   # apply new migrations
dotnet run --project src/NexoraRent.Api -- seed      # owner account, branches, cars, extras, settings
dotnet run --project src/NexoraRent.Api -- grant-platform-owner <email>   # first platform owner (ADR 9)
```

`migrate` keeps the `_migrations` table and advisory lock of the old Express runner, so a database
Express migrated carries on where it stopped. Express's `003_local_data.sql`, a snapshot of a local
database with user accounts, is not part of it: new databases get their starter data from `seed`.
Add a schema change as the next numbered `.sql` file (007 onwards).
Migrations are never edited once applied, have no down step, and must stay compatible with the
previous release, since it keeps running until the new one takes over.

`seed` reads `SEED_ADMIN_PASSWORD` (12+ characters) for the owner `admin@nexorarentacar.com`.
Without it, a random password is printed once; production requires it.

`grant-platform-owner` is the only way to grant the first platform role: it opens
`/api/v1/platform/*` to an existing staff user (active membership in an open company), and records the
grant in `platform_audit_events`. It refuses once a platform owner exists; running it again for
that owner changes nothing.

In production, run `migrate` once per release before the new version takes traffic (on Railway, as
the pre-deploy command `dotnet NexoraRent.Api.dll migrate`). It uses `MIGRATION_DB_USER` and
`MIGRATION_DB_PASSWORD`, an account separate from the runtime `DB_USER` with the schema privileges
the migrations need, and refuses to run in production without them.

With Docker instead:

```bash
docker compose up --build
```

## Tests

```bash
dotnet test --solution NexoraRent.slnx
```

Integration tests need Docker. Without it they are skipped locally; CI sets `REQUIRE_DOCKER=true`
so they always run there. To run them against a MySQL server of your own instead, set
`TEST_MYSQL_CONNECTION` to a connection string for an empty database whose name ends in `_test`
(every table in it is emptied), with `AllowUserVariables=true`.

## Connect the frontend

In the multirent repo, set `API_URL` to this API and `NEXT_PUBLIC_API_URL=/api/v1`: Next.js
forwards `/api/v1` and `/uploads` here (`client/next.config.ts`), so the refresh cookie stays
first-party.

Storefront requests may name their store by host: the edge sends `X-Nexora-Host` with
`X-Nexora-Edge-Key` (`STOREFRONT_EDGE_KEY`, see `.env.example`), and the host must be a
verified row of `tenant_domains`. Requests without the header keep going to the initial
company until `STOREFRONT_REQUIRE_HOST=true`.

## Naming

The product is called MultiRent. The .NET projects (`NexoraRent.*`), the `X-Nexora-*` edge
headers and the `nexorarent.com` platform domain keep their original names, since renaming them
would touch deployments and clients for no functional gain.
