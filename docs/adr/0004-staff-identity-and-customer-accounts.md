# 4. Global staff identities, per-tenant customer accounts

**Status:** accepted · December 2026 · Blueprint ADR-0002 · §19 Q3 (answered by the owner)

## Context

Today one `users` table holds everyone, with `role` in
`customer | staff | manager | owner | driver`, and `email` is globally unique. The blueprint
recommends a global login for everyone. The business owner decided that **customers have a
separate account per rental company**: the same person registers again at each company's
storefront, and no company can learn that the person also rents elsewhere.

## Decision

Split identities by who they belong to:

| Who | Table | Email unique | Login on |
|---|---|---|---|
| Platform staff, tenant staff, drivers | `users` (platform-owned) | globally | the admin app (`app.` host) |
| Customers | `customer_accounts` (tenant-owned) | per tenant: `UNIQUE (tenant_id, email)` | that tenant's storefront |
| Guests | none: the reservation keeps name, email, phone | — | manage booking by signed link |

- `users` loses its `role` column (contract phase). What a staff user may do comes only from
  `tenant_memberships` and their role assignments ([ADR 6](0006-rbac-permissions.md)), or
  from `platform_staff_assignments`. One person can be staff at two tenants with different
  roles.
- `customer_accounts` has its own password hash, verification state and profile. Loyalty,
  reviews and reservations reference `customer_account_id` with the composite key
  `(tenant_id, customer_account_id)`.
- Tokens are typed. A staff access token carries `sub` = user id and `typ=staff`; a customer
  token carries `sub` = customer account id, `tid` = tenant id and `typ=customer`. A customer
  token is rejected on any host that does not resolve to the same tenant, and on every staff
  route. Refresh sessions record the subject type and, for customers, the tenant.
- A staff member who also rents a car does it as a customer of that tenant with a separate
  customer account. Staff accounts are never used to book.

## Migration of current data

In the initial tenant (blueprint §14): `role = customer` rows move to `customer_accounts` with
the same id, so existing reservation, review and loyalty references stay valid; their
password hashes move as they are, so customers keep their passwords. `staff`, `manager`,
`owner` and `driver` rows stay in `users` and get a membership with the mapped roles
([ADR 6](0006-rbac-permissions.md)). A staff user with their own customer history
(reservations, reviews, loyalty, notification log) also gets a customer account, and all of
that history moves to it ([data ownership map](../saas/data-ownership.md#existing-data-in-the-initial-tenant)).
Existing refresh sessions are revoked once at cutover.

**Rollout**, in the same expand → backfill → enforce/contract order as ADR 7:

1. **Expand + backfill** (`009_customer_accounts_expand.sql`, `CustomerAccountsBackfill`):
   nullable `customer_account_id` next to `user_id` in reservations, reviews, loyalty accounts
   and the notification log; every `migrate` copies customers into `customer_accounts`, keeps
   them in sync while the code still writes `users`, and links the references by email.
2. **Cutover:** customer sign-up, login and sessions on `customer_accounts` with typed,
   tenant-bound tokens; the repositories read and write `customer_account_id`. The backfill's
   check (customers without an account, rows without `customer_account_id`) must be empty
   first, and the cutover release must still take over a customer the previous release signs
   up in `users` while it is being replaced (copy on first login).
3. **Contract:** drop `user_id` from those tables and `users.role`; staff of other tenants and
   other tenants' storefronts open up.

## Consequences

- Strong privacy between tenants and no cross-tenant account linking to get wrong.
- A customer who rents from three companies has three passwords. Password reset, email
  verification and rate limits are per tenant.
- Two authentication paths to test. Shared code (hashing, token issuing, lockout) stays one
  implementation, parameterised by subject type.

## Rejected

- **One global login for customers** (blueprint default): rejected by the owner.
- **Keep one `users` table with a nullable `tenant_id`:** mixes the two uniqueness rules in
  one table and makes "is this a staff identity?" a runtime check instead of a type.
