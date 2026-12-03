# 9. Platform administration and audited support access

**Status:** accepted · December 2026 · Blueprint ADR-0011 · §4.6

## Context

A second company cannot be added, suspended or closed without SQL. The tables for platform
staff exist (`platform_staff_assignments`, `platform_audit_events`, from
`007_tenancy_expand.sql`), but nothing reads them. ADR 5 reserves `/api/v1/platform/*` for
requests that run in no tenant, and ADR 6 lists the platform roles: a platform role grants
nothing inside a tenant. This ADR decides what platform staff may do, how they get in, and how
they may look at a tenant's data when a tenant needs help.

The risk to avoid is the usual "super admin": one flag that skips every tenant check. One
stolen session would then expose every company, and nobody could tell afterwards what was
read.

## Decision

### Platform staff and roles

Platform staff are ordinary `users` (ADR 4). They sign in at `/auth/staff/login` with the same
staff token as anyone else. Today staff sign-in refuses a user without an active membership
(`StaffLoginAsync`), so sign-in and session renewal will accept a user who has **either** an
active membership **or** a platform assignment. With neither, sign-in fails exactly as it
does today, so it reveals nothing about the account. A platform-only user's token opens only
`/api/v1/platform/*`, because every admin route still needs a membership or a support session.
What they may do on the platform comes only from their
`platform_staff_assignments` rows, read from the database on every request, as memberships are
(ADR 6). Code checks named permissions, never role keys:

| Permission | Allows |
|---|---|
| `platform.tenants.read` | list companies, with status, brands, domains and owners |
| `platform.tenants.create` | create a company in `trial` |
| `platform.tenants.status` | activate, suspend, reopen a company |
| `platform.tenants.close` | close a company (final) |
| `platform.tenants.invite_owner` | invite or re-invite a company's owner (never a platform staff account) |
| `platform.staff.grant` | grant and revoke platform roles |
| `platform.audit.read` | read `platform_audit_events` |
| `platform.support.read` | open a read-only support session |
| `platform.support.write` | open a support session that may change data |

| Role (`role_key`) | Tier | Permissions |
|---|---|---|
| `platform_owner` | P0 | all |
| `platform_security` | P1 | tenants.read, tenants.status, audit.read, support.read, support.write |
| `platform_sre` | P1 | tenants.read, audit.read, support.read |
| `platform_billing` | P1 | tenants.read (billing arrives in Phase 4) |
| `platform_support` | P2 | tenants.read, support.read |
| `platform_sales` | P2 | tenants.read, tenants.create |
| `platform_auditor` | P2 | tenants.read, audit.read |

- **Owner invitations never reach platform staff** (security review, December 2026). An
  invitation is accepted into a permanent `tenant_owner` membership, which is exactly the
  per-tenant membership rejected below: no session, no time limit, documents readable. So a
  company cannot be created for, or an owner invitation sent to, an account with a platform
  role, and an invitation is refused at acceptance if its account gained a role since. Support
  lost `tenants.invite_owner`: with it, a P2 role could invite itself into any company.
- **Bootstrap.** The first `platform_owner` is granted by a CLI command of the API
  (`grant-platform-owner <email>`, beside `migrate` and `seed`), run by someone with database
  access. It grants only to an existing user with an active membership in an open company,
  so a customer's old `users` row (ADR 4) can never become one, and only while no owner exists:
  it is not a way to add owners. No endpoint can create the first
  platform role, and the last `platform_owner` cannot be revoked.
- **Granting and revoking** (since two-factor sign-in, ADR 10): a person with
  `platform.staff.grant` (the owner) grants and revokes roles under `/api/v1/platform/staff`,
  each time with a reason, and each change writes `platform_staff.grant` or
  `platform_staff.revoke` in the same transaction. A role goes only to an account that already
  works for an open company or the platform and has two-factor sign-in on; a customer's account
  gets the same answer as an unknown email. Nobody changes their own roles. Revoking a role also
  ends that person's open support sessions which their remaining roles no longer allow.
- **Separate from tenants.** A platform role opens no `/api/v1/admin/*` route. A tenant
  membership opens no `/api/v1/platform/*` route. One person can hold both, and each request
  uses only the one its route belongs to.

### Company lifecycle

`provisioning → trial | active → suspended ⇄ active → closed`

- **Create** (`platform.tenants.create`) runs in one transaction. It creates:
  - the tenant, in `trial`;
  - its legal entity and first brand;
  - the verified domain `{slug}.nexorarent.com`;
  - an invitation for the owner's email with the `tenant_owner` role.

  Slugs follow the existing rules (ASCII, reserved names refused, ADR 5).
- **Owner invitation** uses `tenant_invitations`. Only a SHA-256 hash of the token is stored, the
  token expires after 7 days, and it can be used once. Until the API sends email, the token link
  is shown once to the platform user, who passes it on. Accepting it creates the `users` row if
  needed, plus an active membership with `tenant_owner`. Re-inviting revokes the open
  invitation.
- **Suspend** stops staff sign-in to that company and closes its stores. This is what the code
  does today (`MembershipRepository`, `StorefrontRepository` allow only `active` and `trial`).
  ADR 5's "read-only staff access" for a suspended tenant is replaced by this until §19 Q8
  (what happens to confirmed rentals) is answered. Reopening restores both.
- **Close** is final: the company is never served again. Its data is kept until the export and
  retention rules of Phase 3 decide its deletion. Closing needs the slug typed again.
- Suspend, reopen and close need a written reason.

### Support sessions

Platform staff see a tenant's data only inside a **support session**. There is no permanent
access and no impersonation of a staff member or customer.

- **Opening a session.** A user with `platform.support.read` or `platform.support.write` opens a
  session for one tenant. Opening it requires:
  - a reason (free text plus an optional ticket reference);
  - a mode, `read` or `write`;
  - a length of at most 60 minutes.

  A session cannot be extended. A new one needs a new reason. Sessions live in a new table,
  `platform_support_sessions` (id, actor, tenant, mode, reason, started, expires, ended).
- **Using it.** The admin app calls the normal `/api/v1/admin/*` routes with
  `X-Support-Session: <id>` instead of `X-Tenant-Id`. The staff access filter then takes the
  tenant from a session that is open, unexpired and owned by the caller. The permissions come
  from the session's mode, not from a membership:
  - `read`: every `*.read` permission of the Tenant Administrator role;
  - `write`: the Tenant Administrator role without role grants, ownership, refunds and exports.

  Storefront and customer routes never accept a session. A suspended or closed company accepts
  no session, as it accepts none of its own staff, and a person has at most one open session per
  company. Refunds and exports have no permission of their own yet; when they get one, it stays
  out of `write`. Only the company's owners and administrators see the session list
  (`support_sessions.view`), never a session itself.
- **Everything is recorded.** Every request in a session, reads included, writes a
  `platform_audit_events` row (actor, session, tenant, method, path, status). Writes also get
  the tenant's `admin_audit_log` row as today, marked with the session. The tenant's owner can
  see every session on their company: who opened it, why, when, and in which mode.
- **Consent.** In Phase 1 a session needs no approval from the tenant, but the tenant can see
  it afterwards. Tenant approval of write sessions is a Phase 3 option (sensitive actions,
  ADR 6).

### Audit of platform actions

Every platform write records its `platform_audit_events` row **in the same transaction** as
the change. Without the row there is no change. The row holds the request id, actor, action
(`tenant.create`, `tenant.suspend`, `platform_staff.grant`, `support_session.open`, …), the
target tenant and id, the reason, and a summary of the change. Platform reads of the company
list are not recorded. Reads inside a support session are.

### Tests

- The cross-tenant matrix gets a platform actor.
- Tenant staff and customers get 403 on every `/api/v1/platform/*` route.
- Platform staff get 403 on `/api/v1/admin/*` without a session.
- A session for one tenant opens no other tenant.
- An expired or ended session gets 403.
- A `read` session gets 403 on every write.

The coverage guard keeps new platform routes in the matrix.

## Consequences

- Adding a company becomes an API call instead of SQL, and every platform action can be traced
  to a person and a reason.
- Support work is slower than with a permanent admin view: open a session, give a reason,
  repeat after an hour. That cost is intended.
- One more database read per platform or support request (assignments or session), the same
  trade as ADR 6: revocation takes effect at once.
- MFA for staff sign-in becomes a prerequisite for having more than one platform user. Done in
  [ADR 10](0010-staff-mfa.md): the platform area needs a two-factor session.

## Rejected

- **A super-admin flag that bypasses tenant checks:** one stolen session exposes every
  company, and reads leave no trace.
- **Impersonating a tenant user or customer:** the audit trail would show the user's name, not
  the support person's, and customer impersonation would break the per-company accounts of
  ADR 4.
- **Giving platform staff a membership in each tenant:** permanent access, and it blurs who is
  the company's staff.
- **Platform roles in the JWT:** stale for the token lifetime (as in ADR 6).

## Open questions for the owner

- Who besides the owner needs a platform role in Phase 1, given that more roles wait for MFA?
- Should tenants approve support sessions before they open, at least in `write` mode?
- Is 60 minutes the right maximum length for a session?
