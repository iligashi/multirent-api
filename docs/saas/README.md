# MultiRent SaaS

MultiRent (formerly NexoraRent) is becoming a multi-tenant SaaS: many rental companies, each with its own brands,
storefronts, fleet, staff and customers, isolated from each other. The full target design is
the *NexoraRent SaaS Architecture Blueprint* (v1.0, 27 November 2026, kept by the owner); this
folder holds the decisions we take from it and where the work stands.

## Status

| Phase | What | Status |
|---|---|---|
| 0 | Architecture decisions (ADRs, ownership map) | done (#21) |
| 1 | Tenancy foundation: tenants, brands, domains, memberships, tenant context, composite keys, backfill | **in progress**: expand + backfill (`007_tenancy_expand.sql`, `TenancyBackfill`, #22); staff tenant context and permissions (#23); tenant-scoped repositories (#24); enforce: NOT NULL, composite foreign keys, per-tenant unique keys (`008_tenancy_enforce.sql`, #25); storefront host resolution (`X-Nexora-Host` + edge key, #26); customer accounts expand + backfill (`009_customer_accounts_expand.sql`, #27); customer accounts cutover: typed tokens, staff login at `/auth/staff/login` (`010_customer_accounts_cutover.sql`, #28); contract, code: roles from memberships, every company open (#29), legacy takeover removed (#30); contract, migration: `users.role` and customer `user_id` dropped (`011_customer_accounts_contract.sql`); cross-tenant test matrix (#32); platform administration: companies, audit, support sessions, staff MFA, audit viewer, platform staff roles; security review (December 2026): blog post HTML sanitized, platform staff can no longer be invited as a company's owner |
| 2 | Core rental domain on tenant rules (fleet, branches, reservations, pricing, customers) | in progress: per-brand prices, rental drivers, booking concurrency, branches, document scans, and car and brand branches done (see below) |
| 3 | Staff operations and RBAC (invitations, branch scopes, sensitive actions) | in progress: company staff, branch scopes and recent sign-in done (see below) |
| 4 | Finance and platform billing | in progress: subscription billing on a demo provider (see below) |
| 5 | Tenant onboarding, branding, custom domains | |
| 6 | Enterprise readiness | |

Every open company can be used by its staff, and each of its verified hosts serves its own
store. A storefront request without a host still belongs to the tenant that owns the existing
data (`IDataTenant`) unless `STOREFRONT_REQUIRE_HOST` is set.

**Release blocker:** no second real rental company until the cross-tenant test matrix
(blueprint §13.2) passes in CI and an independent security review is done. The matrix is
`tests/NexoraRent.IntegrationTests/CrossTenantMatrixTests.cs`; the security review is still to do.

### Phase 1, still to do: platform administration

The platform tables exist (`platform_staff_assignments`, `platform_audit_events`, from
`007_tenancy_expand.sql`). Running a second company needed a minimal platform API instead of
`migrate`, `seed` or SQL; self-service onboarding stays in Phase 5.

1. **ADR: audit and support access** (blueprint ADR-0011): done,
   [ADR 9](../adr/0009-platform-administration-and-support-access.md). Its open questions
   for the owner are listed at its end.
2. **Platform access:** done. `/api/v1/platform/*` runs in no tenant and is open only to a user
   with a platform role (`PlatformAccess`, first route `GET /platform/me`). Staff sign-in accepts
   platform-only users. The first owner is granted by `grant-platform-owner <email>`, never by an
   endpoint. A platform role grants nothing inside a tenant.
3. **Company management:** done. Under `/api/v1/platform/companies`: list companies with their
   brands, domains, owners and open owner invitation; create one in `trial` with its legal
   entity, brand, verified `{slug}.nexorarent.com` domain and owner invitation; re-invite the
   owner; activate, suspend, reopen and close it (a reason each time, the slug typed again to
   close). Each route checks its own platform permission. The owner accepts at
   `POST /auth/staff/invitations/accept`: the token is shown once, stored as a SHA-256 hash,
   expires after 7 days and works once; an existing account must give its password.
4. **Audit:** done. Every create, invitation, acceptance and status change writes its
   `platform_audit_events` row (actor, request, action, tenant, reason, summary) in the same
   transaction.
5. **Support sessions:** done (`012_support_sessions.sql`). A user with `platform.support.read`
   (or `.write` for write mode) opens a session for one open company at
   `POST /platform/companies/{id}/support-sessions` with a reason, an optional ticket reference,
   a mode and at most 60 minutes; one open session per company and person, never extended.
   `GET /platform/support-sessions` lists the caller's open ones, `POST …/{id}/end` ends one.
   The admin app then calls `/api/v1/admin/*` with `X-Support-Session` instead of `X-Tenant-Id`:
   the company and permissions come from the session (`read`: every `.read` permission; `write`:
   the administrator role without staff management). Every request, refused ones included, is a
   `support_session.request` event with method, path and status, recorded before it runs; writes
   also mark `admin_audit_log.support_session_id`. The company's owners and administrators see
   every session at `GET /admin/support-sessions` (`support_sessions.view`). Revoking the
   platform role, suspending the company, ending or expiry close the session at once.
6. **Tests:** done. `PlatformCompanyApiTests` checks that tenant staff, customers and anonymous
   callers are refused on every `/api/v1/platform/*` route, and the matrix lists each platform
   route. `SupportSessionApiTests` checks that platform staff get 403 on tenant routes without a
   session, that a session opens only its company, that read mode refuses writes, and that
   ended, expired, foreign and revoked sessions get 403.
7. **Two-factor sign-in:** done ([ADR 10](../adr/0010-staff-mfa.md)). Staff set up an
   authenticator app at `/auth/staff/mfa`; sign-in then asks for a code
   (`/auth/staff/login/mfa`). Every platform route and support session needs a two-factor
   session. Production needs `MFA_ENCRYPTION_KEY`.
8. **Audit viewer:** done. `GET /platform/audit` (`platform.audit.read`, two-factor session)
   lists `platform_audit_events` newest first, paged, filtered by company, person, action,
   support session and UTC day. Requests made inside support sessions are left out unless asked
   for (`requests=include|only`) or one session is named. `GET /platform/audit/filters` lists the
   actions and people in the log.
9. **Platform staff:** done. `GET /platform/staff` lists who holds which platform role;
   `POST /platform/staff` grants one (`email`, `role_key`, `reason`) and
   `POST /platform/staff/{userId}/revoke` revokes one (`role_key`, `reason`), both for
   `platform.staff.grant` with a two-factor session. Only staff accounts with two-factor sign-in
   on can get a role, nobody changes their own, the last owner stays, and a revocation ends the
   support sessions it allowed. `PlatformStaffApiTests` covers each rule.
10. **Next:** the independent security review (release blocker above).

### Phase 2: core rental domain on tenant rules

1. **Per-brand prices:** API done ([ADR 11](../adr/0011-per-brand-pricing.md)). A brand can
   override a car's day and week price (`brand_car_prices`); the brand comes from the storefront
   host, never the request. Car lists, filters, sorting, car pages and booking totals use it, and
   `reservations.brand_id` records which brand sold a booking. Staff manage overrides at
   `/admin/pricing/cars/{carId}/brands` (`pricing.read` / `pricing.manage`).
   `BrandPricingApiTests` and the matrix cover it. Admin screen: done (car edit page).
2. **Rental documents and driver checks:** API done
   ([ADR 12](../adr/0012-rental-drivers-and-documents.md)), with the Kosovo defaults below.
   `rental_drivers` holds each rental's primary and additional drivers; documents are checked on
   save (age 21, licence held 2 years, category B, licence and ID valid until return) and a
   reservation becomes `active` only when it has a primary driver and every driver passed.
   `customers.documents.read` / `.manage` (owner and administrator only, never read-mode support
   sessions); every view and change is audited; a daily job removes the personal fields a year
   after the rental closes unless held. Routes under `/admin/reservations/{id}/drivers`;
   `RentalDriverApiTests`, the support-session tests and the matrix cover it. Admin screen: the
   reservation detail. Scans: item 5.
3. **Booking concurrency:** API done
   ([ADR 13](../adr/0013-booking-concurrency.md)). One rule (`CarOccupancy`) decides whether a
   booking holds its car, and every booking write takes the car's lock first, so two requests
   for the same time cannot both succeed. An unanswered `pending` booking holds its car for
   24 hours, then the hold job marks it `expired`; staff may still confirm it if the time is
   free. Booking requests may send an `Idempotency-Key`: a retry returns the booking already
   made (`Idempotent-Replayed: true`), a key reused for other details is refused with 422. Each
   company sets `turnaround_minutes` (0 to 1440, default 0), kept free around every booking.
   `BookingConcurrencyApiTests` cover the burst, retries, expiry and turnaround. Admin screens:
   the settings page (turnaround), the reservations list and detail (expired, hold time).
   Customer expiry notices wait for the outbox (blueprint ADR-0010).
4. **Branches:** done ([ADR 14](../adr/0014-branches.md)). `locations` became `branches`
   (migration 018; a `locations` view covers the deploy window until a contract migration drops
   it). Staff with `settings.manage` add, change, close and reopen branches at
   `/admin/branches`; there is no delete, and a closed branch takes no new bookings. Names are
   unique per company. `GET /branches` and `GET /admin/branches` replace `/locations`, which
   stays as an alias until every client has moved. `BranchApiTests` and the matrix cover it.
   Admin screen: Branches. A car's home branch and the branches a brand offers: item 6.
5. **Document scans:** done ([ADR 15](../adr/0015-private-document-storage.md)). Photos of a
   driver's licence, ID card or passport (migration 019, `driver_document_scans`). A company
   turns them on with `document_scans_enabled` (off by default). Uploads are re-encoded to WebP
   (up to 2400 px, no metadata) and kept in a private bucket of their own,
   `DOCUMENT_STORAGE_BUCKET`; the API refuses to start without it, or with the public image
   bucket. Files are served only by the API with `no-store`, never by link, and every read is
   audited. At most 10 per driver; they go 90 days after the rental closes unless the driver is
   held, and with the driver. `DocumentScanApiTests` and the matrix cover it. Admin screens: the
   reservation detail (drivers) and Settings.
6. **Car and brand branches:** done ([ADR 16](../adr/0016-car-and-brand-branches.md)). A car
   may have a home branch (`cars.home_branch_id`) and a brand may choose the branches it offers
   (`brand_branches`, migration 020); a brand that chooses none offers all of them. A brand's
   storefront lists only its branches and the cars based there (or based nowhere), and refuses
   bookings of other cars or at other branches. Staff routes and host-less requests are not
   narrowed. `GET /admin/brands` and `PUT /admin/brands/{id}/branches`; `home_branch_id` on the
   car writes. `BranchLinkApiTests` and the matrix cover it. Admin screens: the car form and
   Branches.

### Phase 3: staff operations and RBAC

1. **Company staff:** done ([ADR 17](../adr/0017-company-staff-management.md)). With
   `staff.manage`, a company lists its staff and open invitations, invites someone with a role
   (the link is shown once until the API sends email), replaces a member's roles, and suspends,
   reactivates or removes them (`/admin/staff`). Owners are managed only by owners
   (`staff.owners.manage`), nobody changes their own roles or access, platform staff never join,
   and a removed member comes back with only the role of a new invitation. `StaffApiTests` and the
   matrix cover it. Admin screen: Staff.
2. **Branch scopes:** done ([ADR 18](../adr/0018-staff-branch-scopes.md)). A member can be limited
   to some branches (`PUT /admin/staff/{id}/branches`); owners never are. Routes are closed to
   scoped staff unless marked branch-aware: bookings (with their drivers, scans and invoice) picked
   up or returned at their branches, the branch list, the cars based at their branches, deliveries
   for their bookings, and a dashboard of their branches' figures. Revenue, customers and the other
   areas follow. `BranchScopeApiTests` cover it. Admin screen: Staff (branches per member).
3. **Sensitive actions:** recent sign-in done ([ADR 19](../adr/0019-recent-sign-in-for-sensitive-actions.md)).
   Every staff change that touches an owner needs a sign-in in the last 5 minutes; the admin app
   asks for the password (`POST /auth/staff/reauthenticate`). Ownership transfer, exports, domain
   changes and large refunds use the same check when built; a second approver comes with the first
   of them. `RecentSignInApiTests` cover it.
4. **Branch teams:** done ([ADR 23](../adr/0023-branch-teams.md)). A branch manager
   (`staff.branch.manage`) invites into their own branches, and changes the roles, branches and
   status of members limited to their branches (`/admin/team`), with roles that give nothing they
   lack and never staff, billing or the support-session log. Invitations carry branches (migration
   024), also from `/admin/staff`. `BranchTeamApiTests` and the matrix cover it. Admin screen: Staff.

### Phase 4: finance and platform billing

1. **Subscription billing:** on a demo provider ([ADR 21](../adr/0021-subscription-billing.md)).
   A company pays a base fee plus a fee per active branch each month, after a 14-day trial. The
   owner (`billing.manage`, owners only) saves a card, cancels and resumes (`/admin/billing`); a
   background cycle charges renewals. Past due: 14 days of warning, then the storefront stops
   taking bookings; from 30 days after that a platform admin may suspend. Companies that existed
   before are complimentary; `platform_billing` switches that with a reason. Billing runs on a
   demo provider that approves or declines test cards and moves no money (`Billing__Provider=demo`,
   the default in Development; off elsewhere unless set). Still to do: the Paddle adapter.
   `BillingApiTests` and `BillingRulesTests` cover it.
2. **Invoice PDFs and failed-charge email** ([ADR 22](../adr/0022-billing-documents-and-email.md)).
   Owners and the platform download each charge as a PDF. The renewal cycle emails the owners
   when a renewal fails, a trial ends without a card or a renewal is due with no card, through an email outbox written in the
   same transaction and sent by a background sender with retries (`Email__Transport`: `smtp`,
   `pickup` in Development, `none` elsewhere by default). `BillingDocumentsTests` and
   `BillingApiTests` cover it.
3. **Billing for administrators:** done ([ADR 24](../adr/0024-billing-view.md)). `billing.view`
   (owners and administrators) shows the next charge and past invoices with their PDFs, never the
   card; saving a card, cancelling and resuming stay with owners. Admin screen: Billing (read-only).
4. **Store profiles:** done ([ADR 25](../adr/0025-storefront-profile.md)). `GET /storefront` gives
   each store its own name, tagline, about text, contact details, hours and social links from the
   company's public settings. `StorefrontProfileTests` and `StorefrontProfileApiTests` cover it.

## Decisions

| ADR | Decision | Blueprint | Status |
|---|---|---|---|
| [1](../adr/0001-dapper-over-ef-core.md) | Dapper and hand-written SQL | — | accepted |
| [2](../adr/0002-pool-tenancy.md) | Pool tenancy, four isolation layers | ADR-0001 | accepted |
| [3](../adr/0003-tenant-brands-and-legal-entities.md) | Tenant = company with brands and legal entities | §19 Q1 | accepted |
| [4](../adr/0004-staff-identity-and-customer-accounts.md) | Global staff identities, per-tenant customer accounts | ADR-0002, §19 Q3 | accepted |
| [5](../adr/0005-tenant-resolution.md) | Tenant from storefront host or validated membership | ADR-0003, §19 Q11 | accepted |
| [6](../adr/0006-rbac-permissions.md) | Named permissions, roles on memberships, checked per request | ADR-0004 | accepted |
| [7](../adr/0007-tenant-aware-keys.md) | `(tenant_id, id)` composite keys; expand → backfill → enforce → contract | ADR-0005 | accepted |
| [8](../adr/0008-express-retirement.md) | Express retired, schema owned here | ADR-0012 | accepted |
| [9](../adr/0009-platform-administration-and-support-access.md) | Platform roles, company lifecycle, audited support sessions; no super-admin bypass | ADR-0011 | accepted |
| [10](../adr/0010-staff-mfa.md) | TOTP two-factor sign-in for staff, required for the platform | ADR-0011 | accepted |
| [11](../adr/0011-per-brand-pricing.md) | Per-brand car prices from the storefront host | §19 Q1 | accepted |
| [12](../adr/0012-rental-drivers-and-documents.md) | Rental drivers, document checks before pick-up, audited reads, one-year retention | §19 | accepted |
| [13](../adr/0013-booking-concurrency.md) | Per-car lock, one occupancy rule, 24-hour pending holds, idempotent booking requests, per-company turnaround | ADR-0006 | accepted |
| [14](../adr/0014-branches.md) | `locations` become company-managed `branches`; closed, never deleted | data ownership map | accepted |
| [15](../adr/0015-private-document-storage.md) | Document scans in a private bucket, served only through the API, opt-in, 90-day retention | 0009 | accepted |
| [16](../adr/0016-car-and-brand-branches.md) | A car's home branch; a brand offers chosen branches (none chosen = all) and the cars based there | ADR 3 | accepted |
| [17](../adr/0017-company-staff-management.md) | A company invites and manages its own staff; owners only by owners, nobody changes themselves | ADR-0004 | accepted |
| [18](../adr/0018-staff-branch-scopes.md) | Staff can be limited to some branches; routes are closed to them unless branch-aware | ADR-0017 | accepted |
| [19](../adr/0019-recent-sign-in-for-sensitive-actions.md) | Owner changes need a sign-in in the last 5 minutes; re-authentication renews it | ADR-0006 | accepted |
| [20](../adr/0020-bulk-actions.md) | Bulk actions: one change for up to 100 bookings, cars, reviews or messages, each answered on its own | — | accepted |
| [21](../adr/0021-subscription-billing.md) | Subscription billing: base fee + fee per active branch, 14-day trial, grace then paused bookings; demo provider until Paddle | §19 Q7, Q8 | accepted |
| [22](../adr/0022-billing-documents-and-email.md) | Invoice PDFs; an email outbox (same transaction, background sender, retries) and failed-charge emails to owners | Phase 4 | accepted |
| [23](../adr/0023-branch-teams.md) | Branch managers invite and manage members limited to their branches, with roles that give nothing they lack | ADR-0017 | accepted |
| [24](../adr/0024-billing-view.md) | `billing.view`: administrators see the next charge and invoices, never the card; only owners manage billing | ADR 21 | accepted |
| [25](../adr/0025-storefront-profile.md) | Each store shows its own company profile from public settings only, every value checked | ADR 3, 5 | accepted |

Written in the phase that needs them: reservation/payment/ledger separation (0007, Phase 4), plans and entitlements (0008, Phase 4: [ADR 21](../adr/0021-subscription-billing.md)),
file storage and signed access (0009, Phase 1–2: private documents in [ADR 15](../adr/0015-private-document-storage.md)), jobs and outbox (0010, Phase 2), audit and
support access (0011, Phase 1: [ADR 9](../adr/0009-platform-administration-and-support-access.md)), export and retention (0013, Phase 3), enterprise isolation
(0014, Phase 6).

See also the [data ownership map](data-ownership.md).

## Business decisions

Answered by the owner (December 2026; pricing per brand, customer accounts, market and
document defaults on 2 December 2026):

- **Tenant:** a rental company that can run several brands and legal entities (ADR 3).
- **Customers:** a separate account per rental company; guest booking stays (ADR 4).
- **Storefronts:** `{brand}.nexorarent.com` subdomains first; custom domains later (ADR 5).
- **Fleet:** shared across a company's branches; one-way rentals allowed (ADR 3).
- **Pricing per brand:** brands of one tenant may price the same car differently, so prices
  belong to a brand, not only to the car.
- **Customer accounts:** one account per rental company (tenant), shared by all its brands
  (confirms ADR 4).
- **Market:** Kosovo only for now: currency EUR, time zone `Europe/Belgrade`, storefront
  languages Albanian and English. Other countries and currencies are out of scope until asked.
- **MultiRent pricing (Q7, December 2026):** a monthly base fee plus a fee per active branch,
  after a 14-day trial; card payments (ADR 21).
- **Overdue companies (Q8, December 2026):** 14 days of grace with a warning, then the storefront
  takes no new bookings while staff keep working and confirmed rentals run; a platform admin may
  suspend 30 days after that (ADR 21).
- **Payment provider (Q6, in part):** Stripe does not serve Kosovo companies; Paddle is the
  intended live provider. Until its account exists, billing runs on a demo provider (ADR 21). Who
  owns merchant accounts for a company's own customer payments is still open.

### Rental documents and driver checks: defaults for Kosovo

The owner asked for sensible defaults now, to be revisited before a company needs something
else. They follow the Kosovo Law on Personal Data Protection (No. 06/L-082, GDPR-aligned):
collect only what the rental needs, limit who sees it, delete it when it is no longer needed.

| Topic | Default |
|---|---|
| Documents per driver | Driving licence (number, issuing country, expiry, category B) and an identity document: Kosovo ID card or passport (type, number, expiry) |
| Checks at pick-up | Driver at least 21; licence held at least 2 years; licence and identity document valid until the return date; every additional driver checked the same way |
| Who may see them | Staff of the renting company with a new `customers.documents.read` permission (owner and administrator roles by default); other companies and platform staff never. Support sessions only in `write` mode and audited: read-mode sessions get every `.read` permission of the administrator role (ADR 9), so Phase 2 must exclude `customers.documents.read` from `SupportSessions.PermissionsFor(Read)` and test it |
| What is stored | The document fields above, the check result and who checked; scans or photos only if the company turns that on, in private storage with signed, short-lived links |
| Retention | Scans and photos deleted 90 days after the rental closes; document fields kept with the rental for 1 year, then removed; longer only while a damage, fine or legal case on that rental is open |
| Audit | Every view and change of driver documents writes `admin_audit_log` |

Each company may later tighten these (higher minimum age, longer licence history); none may
loosen the access and retention rules.

Still open; asked before the phase that needs them (blueprint §19):

| Question | Needed by |
|---|---|
| Who owns merchant accounts for a company's customer payments (Q6, rest) | Phase 4 |
| Tenant data export and its approval (Q9) | Phase 3 |
| RPO/RTO, support hours, uptime commitment (Q12) | Phase 6 |
| Which customers need a dedicated database (Q13) | Phase 6 |
