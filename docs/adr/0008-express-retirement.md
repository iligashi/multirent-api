# 8. Express is retired; this repository owns the schema

**Status:** accepted · November 2026 · Blueprint ADR-0012

## Context

The blueprint (§1.3) warned against building tenancy in two APIs and in two migration
systems. Until November 2026 the Express API in nexorarent and this API shared one database,
and the schema lived in Express's `server/migrations`.

## Decision

- Every route is served by this API; Express was deleted (nexorarent#24).
- The SQL migrations moved here (`src/NexoraRent.Infrastructure/Migrations/Sql`), applied by
  `NexoraRent.Api migrate`, using the same `_migrations` table and lock name as Express, so a
  database migrated by Express continues where it stopped. `003_local_data.sql` was not
  carried over (it was a snapshot that contained real accounts).
- Tenancy is built once, in .NET only.

## Consequences

- One migration owner and one place to review isolation.
- [ADR 1](0001-dapper-over-ef-core.md) said to reconsider EF Core when Express was gone. We
  keep Dapper: the tenant predicate must stay visible in each query (ADR 2), and the existing
  SQL is tested.
- Rate limits are in memory (Express used Redis); one API instance until they move to a
  shared store.
