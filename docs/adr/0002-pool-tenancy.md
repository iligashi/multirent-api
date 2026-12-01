# 2. Pool tenancy: one schema, `tenant_id` on every tenant-owned row

**Status:** accepted · December 2026 · Blueprint ADR-0001 · Review: before the first enterprise deal

## Context

NexoraRent is turning from one rental company's site into a SaaS for many rental companies
(tenants). The [SaaS blueprint](../saas/README.md) compares three isolation models:

| Model | Layout | Cost |
|---|---|---|
| Pool | Shared app and schema, `tenant_id` on every tenant row | Lowest |
| Bridge | Shared app, a schema or database per tenant | Medium–high (provisioning, N× migrations) |
| Silo | Dedicated app and database per tenant | Highest |

We have one paying business today, one Railway MySQL instance and one API instance. MySQL
has no PostgreSQL-style row-level security, so whatever we pick, isolation in a shared
database is enforced by the application, database constraints and tests.

## Decision

Start with **Pool**: one MySQL 8.4 schema, and a `tenant_id CHAR(36) NOT NULL` column on
every tenant-owned table ([ownership map](../saas/data-ownership.md)). Isolation rests on
four layers, all required:

1. **Tenant context from the server** ([ADR 5](0005-tenant-resolution.md)); never from a
   request body or an unchecked header.
2. **Tenant-scoped repositories:** every tenant-owned repository method takes a `TenantId`
   as its first argument, and every query has `tenant_id = @TenantId` in its predicate.
   There is no "get by id" without a tenant.
3. **Composite keys** ([ADR 7](0007-tenant-aware-keys.md)): a row of tenant A cannot
   reference a row of tenant B, even if the application forgets to check.
4. **The cross-tenant test matrix** (blueprint §13.2) runs in CI for every route
   (`CrossTenantMatrixTests`). Two companies with a row in every tenant-owned table probe each
   other as staff, as a store and as a customer: another tenant's id is a 404, a write naming
   it is refused, no response holds its ids or texts, and its rows are unchanged afterwards.
   A mapped route with neither a probe nor a written exemption fails the build.

Keep connection creation behind the one factory (`MySqlConnectionFactory`), which can later
take a `TenantId`, so a Bridge or Silo tenant can be routed to its own database without touching
repositories.

## Consequences

- Cheap to run: one database, one migration run, one backup.
- One missed `tenant_id` predicate is a data leak. That is why layers 2–4 are mandatory and
  why a second real tenant is blocked until the matrix passes and a security review is done.
- Noisy-neighbour risk: per-tenant rate limits and quotas are needed before large tenants
  join (Phase 3+). The rate limits are in memory today; they move to a shared store before we
  run more than one API instance.
- Per-tenant restore is a filtered export, not a database restore (blueprint §11.5).

## Rejected

- **Bridge/Silo now:** no customer needs it yet, and it multiplies migrations, provisioning
  and monitoring. Revisit under blueprint ADR-0014 when a contract requires it.
- **A `tenant_id` filter in one shared SQL helper only:** hides the predicate from review
  and makes raw SQL easy to miss. The predicate stays visible in each query.
