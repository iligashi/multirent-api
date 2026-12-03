# Data ownership map

Every table is **platform-owned** (no `tenant_id`), **tenant-owned** (`tenant_id NOT NULL`,
composite keys per [ADR 7](../adr/0007-tenant-aware-keys.md)) or **global reference** (shared,
read-only to tenants). Nothing is left unclassified: a new table states its class in its
migration's header comment, and review rejects a tenant-owned table without `tenant_id`.

## Existing tables

| Table | Class | Change in Phase 1 | Notes |
|---|---|---|---|
| `users` | platform | drop `role` (contract step) | Staff, drivers and platform staff only; customers move out ([ADR 4](../adr/0004-staff-identity-and-customer-accounts.md)) |
| `refresh_token_sessions` | platform | add `subject_type` (`staff`/`customer`) and nullable `tenant_id`; `user_id` becomes `subject_id` | Sessions are per subject; a customer session is bound to its tenant |
| `_migrations` | platform | none | Migration bookkeeping |
| `branches` (was `locations`) | tenant | renamed by 018 (ADR 14); a `locations` view stays until the contract migration | Pickup and return can be different branches; staff add, change and close them under `/admin/branches` |
| `cars` | tenant | `tenant_id`, `home_branch_id`; `slug`, `license_plate`, `vin` unique per tenant | Shared fleet across the tenant's branches |
| `car_images` | tenant | `tenant_id`, composite FK to `cars` | Storage keys get a tenant prefix (blueprint ADR-0009) |
| `extras` | tenant | `tenant_id` | Optional `brand_id` later ([ADR 3](../adr/0003-tenant-brands-and-legal-entities.md)) |
| `reservations` | tenant | `tenant_id`, `brand_id`, `customer_account_id` (replaces `user_id`); composite FKs to car, branches, customer; `reservation_no` unique per tenant | Guest fields stay |
| `reservation_extras` | tenant | `tenant_id`, composite FKs | |
| `seasonal_pricing` | tenant | `tenant_id`, composite FK to `cars` | |
| `pricing_rules` | tenant | `tenant_id`, composite FK to `cars` | Optional `brand_id` later |
| `reviews` | tenant | `tenant_id`, `customer_account_id` (replaces `user_id`), composite FK to reservation | |
| `blog_posts` | tenant | `tenant_id`, `brand_id`; `slug` unique per tenant | `author_id` stays a staff `users` id, checked against membership |
| `contact_messages` | tenant | `tenant_id`, `brand_id` | Comes in through a storefront |
| `settings` | tenant | primary key becomes `(tenant_id, key)` | Brand-level settings move to `brands` in Phase 5 |
| `car_expenses` | tenant | `tenant_id`, composite FK to `cars` | `created_by` = staff `users` id |
| `maintenance_types` | tenant | `tenant_id` | Seeded per tenant from a default list on provisioning |
| `maintenance_records` | tenant | `tenant_id`, composite FKs to car and type | `created_by` = staff `users` id |
| `loyalty_accounts` | tenant | `tenant_id`, `customer_account_id` unique per tenant | |
| `loyalty_transactions` | tenant | `tenant_id`, composite FKs | Append-only |
| `loyalty_rewards` | tenant | `tenant_id` | |
| `notification_templates` | tenant | `tenant_id`; `(tenant_id, type, channel)` unique | Defaults copied on provisioning |
| `notification_log` | tenant | `tenant_id`, `customer_account_id` | |
| `delivery_assignments` | tenant | `tenant_id`, composite FK to reservation | `driver_id` = staff `users` id with an active membership |
| `driver_locations` | tenant | `tenant_id`, composite FK to assignment | Location data: short retention (blueprint ADR-0013) |
| `admin_audit_log` | tenant | becomes `tenant_audit_events` with `tenant_id`, actor type and correlation id | Platform actions go to `platform_audit_events` |

A column that points at a staff member (`created_by`, `author_id`, `driver_id`, audit
`user_id`) references the platform-owned `users` table. That reference alone is not
authority: the service checks the user has an active membership in the row's tenant.

## New tables in Phase 1

| Table | Class | Purpose |
|---|---|---|
| `tenants` | platform (root) | Registry: id, slug, display name, status (`provisioning`, `trial`, `active`, `suspended`, `closed`), timestamps |
| `legal_entities` | tenant | Invoicing entity: legal name, tax number, address, default currency |
| `brands` | tenant | Storefront identity, linked to one legal entity |
| `brand_branches` | tenant | Which branches a brand offers (no rows = all) |
| `tenant_domains` | tenant | Host → `(tenant_id, brand_id)`; `host` globally unique; verification state |
| `customer_accounts` | tenant | Customer login and profile; `UNIQUE (tenant_id, email)` |
| `tenant_memberships` | tenant | User ↔ tenant, status, `permissions_version` |
| `membership_role_assignments` | tenant | Membership → standard `role_key` |
| `membership_branch_scopes` | tenant | Optional branch limits per membership |
| `tenant_invitations` | tenant | Pending staff invitations (hashed token, expiry) |
| `platform_staff_assignments` | platform | Platform roles (P0–P2) |
| `platform_audit_events` | platform | Platform-level actions, including support sessions |

Later phases add plans, entitlements, subscriptions and billing (platform), and payments,
ledger, inspections and documents (tenant), each classified here when designed.

## Existing data in the initial tenant

The backfill ([ADR 7](../adr/0007-tenant-aware-keys.md), step 2) creates one tenant from the
current `settings` (company name), one legal entity and one brand, and sets `tenant_id`
everywhere. Users with `role = customer` become customer accounts with the same id. A staff
user with customer history of their own (reservations, reviews, a loyalty account and its
transactions, notification log rows) also gets a customer account with a new id, and **all**
of those rows move to it in the same backfill step, because staff identities never book
([ADR 4](../adr/0004-staff-identity-and-customer-accounts.md)). The step's check query must
find no `reservations`, `reviews`, `loyalty_accounts` or `notification_log` row whose
customer reference is not a `customer_accounts` id of the same tenant.
