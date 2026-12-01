# 7. Tenant-aware keys: `(tenant_id, id)` composite foreign keys

**Status:** accepted · December 2026 · Blueprint ADR-0005

## Context

With Pool tenancy (ADR 2), the application must never let a row of tenant A point at a row of
tenant B (a reservation of A for a car of B, a review of A on a reservation of B). Application
checks can be forgotten; the database can enforce this cheaply.

All current tables already use `CHAR(36)` UUID primary keys (except `admin_audit_log`,
`BIGINT AUTO_INCREMENT`), so ids are not guessable sequences.

## Decision

- Keep `id CHAR(36)` UUID primary keys; new tables do the same. Ids stay globally unique, so
  logs and URLs need no tenant prefix. Unguessable ids are not treated as a security control.
- Every tenant-owned table gets `tenant_id CHAR(36) NOT NULL` referencing `tenants(id)`, and
  `UNIQUE KEY uq_<table>_tenant_id (tenant_id, id)`.
- Every reference between two tenant-owned tables becomes a composite foreign key:
  `FOREIGN KEY (tenant_id, car_id) REFERENCES cars (tenant_id, id)`, with the same
  `ON DELETE` action as the single-column key it replaces. The old single-column foreign keys
  stay until the contract step, so a delete behaves the same while both exist.
- A reference that is `ON DELETE SET NULL` cannot be composite: setting it to NULL would also
  clear the `NOT NULL` tenant_id. These (`loyalty_transactions.reservation_id`,
  `notification_log.reservation_id`) stay single-column, and the repositories check the
  tenant. References to `users` stay single-column until customer accounts are split (ADR 4).
- Business keys that were global become unique per tenant: `reservations.reservation_no`,
  `cars.slug`, `cars.license_plate`, `cars.vin`, `blog_posts.slug`, `settings.key`,
  `loyalty_accounts.user_id`, `notification_templates (type, channel)` and the new
  `customer_accounts.email`.
- Indexes lead with `tenant_id` for tenant-scoped queries (blueprint §8.3), e.g.
  `(tenant_id, car_id, status, pickup_date, dropoff_date)` replaces
  `idx_res_car_status_dates`. Each change is checked with `EXPLAIN` on a seeded two-tenant
  dataset in the migration PR.
- The booking lock name `nexorarent:reservation:{car_id}` stays, because car ids are globally
  unique. Booking concurrency as a whole is blueprint ADR-0006, decided in Phase 2.

## Rollout (blueprint §14: expand → backfill → enforce → contract)

1. **Expand:** add `tenants`, nullable `tenant_id` columns and the new unique keys.
2. **Backfill:** one idempotent migration step creates the initial tenant, its legal entity
   and brand, and sets `tenant_id` on every row; a check query must find zero nulls.
3. **Enforce:** `tenant_id NOT NULL`, composite foreign keys, per-tenant unique keys; the API
   rejects tenantless access. `migrate` runs the backfill right before this file and refuses to
   start it while any row has no tenant, because MySQL cannot roll back a half-applied file.
4. **Contract:** drop the old single-column keys, `users.role` (done with ADR 4, `011`), and the legacy code paths.

Each step is its own migration file and can ship separately; steps 1–2 are safe while the
current code still runs.

## Consequences

- A cross-tenant reference fails with a foreign-key error even if a check is missing.
- Slightly larger indexes (an extra 36-byte leading column).
- Migrations that rebuild foreign keys lock tables briefly; run them in a quiet window.

## Rejected

- **Switching to binary UUIDs or ULIDs now:** a full-table rewrite and a change in every
  query for a small gain; revisit if index size becomes a measured problem.
- **Triggers to check tenant equality:** hidden logic, slower, and easy to forget on new
  tables. Composite foreign keys are declarative.
