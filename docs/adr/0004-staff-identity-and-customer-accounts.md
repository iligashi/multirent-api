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
- Tokens are typed. A staff access token carries `userId` = user id and `typ=staff`; a
  customer token carries `userId` = customer account id, `tid` = tenant id and `typ=customer`
  (`userId` is the claim name Express used). A token without `typ` is refused. A customer
  token is rejected (401) on any storefront host that does not resolve to the same tenant, and
  (403) on every staff route. Refresh sessions record the subject type and, for customers, the
  tenant; a refresh must match all three.
- Staff sign in at `/api/v1/auth/staff/login` (a `users` identity with at least one active
  membership; no store involved) and renew at `/auth/staff/refresh`; customers at the store's
  `/auth/login`, `/auth/register` and `/auth/refresh`. Each kind has its own refresh cookie
  (`staffRefreshToken`, `refreshToken`, both on `/api/v1/auth`), so the admin and a store open
  in one browser keep separate sessions.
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
2. **Cutover** (`010_customer_accounts_cutover.sql`): customer sign-up, login and sessions
   on `customer_accounts` with typed, tenant-bound tokens; the repositories read and write
   `customer_account_id` (the API field stays `user_id`). `migrate` runs the backfill right
   before the file and refuses it while a customer has no account or a row has no
   `customer_account_id`. The file makes `user_id` nullable in reviews and loyalty accounts,
   adds `subject_type` and `tenant_id` to refresh sessions (no default, so a session the
   previous release still creates is refused) and revokes every open session. A customer the
   previous release signs up in `users` while it is being replaced is taken over on first
   login, or answered 409 on a second sign-up; rows it writes for existing customers are
   linked by the backfill of the next `migrate`, or at that customer's takeover. From here the
   backfill only adds and links, it never copies `users` over an account.
3. **Contract**, in two releases, so the running release never loses a column it reads:
   1. Code: a staff user's `role` in the API comes from their memberships (the most senior
      standard role, for display only; access is always the request membership's permissions),
      drivers are members holding a driver role, and every open company and its storefronts
      can be used (the `IDataTenant` guards go; a request without a host still belongs to the
      first tenant unless `STOREFRONT_REQUIRE_HOST` is set). The legacy takeover goes too: it
      reads `users.role` and the `user_id` columns, on every customer sign-up, so it must be
      out of the running release before the migration. It is safe only after the cutover
      release is live: that release signs customers up in `customer_accounts`, so nothing new
      lands in `users`. Deployed straight over an older release, a customer that release signs
      up between `migrate` and the switch is in `users` only; run `migrate` once more after the
      switch (its backfill copies and links them).
   2. Migration (`011_customer_accounts_contract.sql`): drop `user_id` from those tables
      (its foreign keys have generated names, so they are looked up by column; the indexes on
      it are dropped by name first, or the composite loyalty key would become unique on the
      tenant alone), make `customer_account_id` NOT NULL in reviews and loyalty accounts, drop
      `users.role`, and give every refresh session a subject type. The migrate-time syncs from
      `users.role` (customers and staff memberships) go with it, so `migrate` refuses the
      cutover and this file while a customer, a customer row or a staff user is not carried
      over: such a database must run the cutover release's `migrate` first. Customers' old
      `users` rows stay; without a membership they cannot sign in as staff. `seed` gives the
      owner a membership with the owner role directly.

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
