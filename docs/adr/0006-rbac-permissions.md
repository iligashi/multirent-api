# 6. Named permissions with scopes, granted through tenant memberships

**Status:** accepted · December 2026 · Blueprint ADR-0004

## Context

Today a staff user's power is a single `users.role` (`staff`, `manager`, `owner`, `driver`),
checked as `role ∈ Roles.Admin` (`AdminAccess.cs`) or `role ∈ ["manager","owner"]`. That
cannot express "this person manages branch A only", "this accountant can read but not refund",
or "this person is owner at one company and agent at another".

## Decision

**Permissions are named strings defined in code**, e.g. `fleet.update`,
`reservations.cancel`, `finance.refunds.approve`, `staff.roles.assign` (catalogue: blueprint
§4.4, kept in `NexoraRent.Core/Authorization/Permissions.cs`). Code checks permissions, never
role names.

**Roles are sets of permissions.** The standard tenant roles of blueprint §4.3 (Tenant Owner,
Tenant Administrator, Branch Manager, Reservation Agent, Fleet Manager, Finance Manager, …)
plus a **Delivery Driver** role (our existing `driver`) are defined in code with a stable
`role_key`. Custom tenant roles (`tenant_roles` + `tenant_role_permissions`) are a later,
plan-gated feature; the tables are designed for them now but stay empty.

**Assignments live on the membership:**

```text
users ──< tenant_memberships (tenant_id, user_id, status: invited|active|suspended|removed)
              ├──< membership_role_assignments (tenant_id, membership_id, role_key)
              └──< membership_branch_scopes   (tenant_id, membership_id, branch_id)
                    no rows = whole tenant; rows = only these branches
```

**The decision is made per request** from the database (blueprint principle 4):
identity → active membership in the resolved tenant → union of its roles' permissions →
branch scope → the resource's own `tenant_id` and `branch_id`. Missing anything = deny. The
result can be cached for a few seconds keyed by `membership_id` plus a `permissions_version`
column bumped on every role, scope or status change, so revocation is effective at once.

**Endpoints declare permissions**, e.g.
`group.MapPut("/{id}", …).RequirePermission(Permissions.FleetUpdate)`. Branch-scoped checks
happen in the application service, which loads the resource with its tenant predicate and
then checks the branch.

**Platform roles are separate** (`platform_staff_assignments`: P0 owner, P1 security, SRE,
billing; P2 support, sales, auditor). A platform role grants nothing inside a tenant;
support access to tenant data is a time-boxed, audited support session (blueprint §4.6,
[ADR 9](0009-platform-administration-and-support-access.md)).

**Sensitive actions** (blueprint §4.5: refunds over a threshold, role grants, exports, domain
changes, ownership transfer) need a recent re-authentication and, where marked, a second
approver. That arrives with the features that need it (Phases 3–4).

## Mapping today's roles (initial tenant backfill)

Nobody gains or loses access on migration day:

| Today | Gets role | Notes |
|---|---|---|
| `owner` | Tenant Owner | Also the tenant's billing contact |
| `manager` | Tenant Administrator | Same as today's manager-only routes |
| `staff` | Operations Staff (legacy) | A role whose permissions are exactly today's staff routes; owners can later move people to narrower roles |
| `driver` | Delivery Driver | Delivery assignments and location updates only |

## Consequences

- One permission check per endpoint, testable as a table (role × endpoint → allow/deny).
- A database read per staff request (cached briefly), in exchange for instant revocation.
- The role catalogue is versioned with the code; changing a standard role is a code review.

## Rejected

- **Roles or permissions inside the JWT:** stale for the token lifetime.
- **Tenant-editable roles from day one:** more UI, more ways to lock yourself out; no tenant
  has asked for it yet.
