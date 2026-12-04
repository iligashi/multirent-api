# ADR 17: A company manages its own staff

**Status:** accepted · December 2026 · Phase 3 · follows ADR 4, ADR 6 and ADR 9

## Context

ADR 6 put roles on memberships and ADR 9 lets the platform invite a company's first owner. After
that, a company cannot add anyone: there is no route to invite a colleague, change what they may
do, or take access away. New staff can only be added by hand in the database. Branch scopes
(Phase 3) need somewhere to be set, too.

## Decision

### Routes (`/admin/staff`, `staff.manage`)

- `GET /admin/staff`: the company's active and suspended members (name, email, status, roles) and
  its open invitations. Removed members are not listed.
- `POST /admin/staff/invitations` with `{ "email", "role_key" }`: invites someone with one role.
  The answer carries the token once, as the platform's owner invitations do (ADR 9); until the API
  sends email, the inviter passes the link on. The database keeps only its hash; it works once and
  expires after 7 days. A new invitation to the same email replaces the open one.
- `DELETE /admin/staff/invitations/{id}`: revokes an open invitation.
- `PUT /admin/staff/{membershipId}/roles` with `{ "role_keys": [...] }`: replaces the member's
  roles (at least one, standard keys only).
- `PUT /admin/staff/{membershipId}/status` with `{ "status": "active" | "suspended" | "removed" }`.
  Suspending keeps the roles, so reactivating restores them. Removing deletes the roles; the person
  comes back only through a new invitation, with only the role it gives.

Invitations are accepted at the existing `POST /auth/staff/invitations/accept`. When the
membership already exists but is not active (removed), its old roles are dropped first, so an
invitation never brings back more than it says.

### Rules

- **Owners are managed only by owners.** A new permission, `staff.owners.manage`, held by the
  owner role only, is needed to invite an owner, grant or take away the owner role, or change an
  owner's roles or status. Administrators manage everyone else.
- **Nobody changes their own roles or status.** No one can lock themselves out or raise their own
  access. Ids are compared as MySQL compares them, whatever their case. With the rule above, a
  company always keeps an active owner: only another owner can take an owner's role or access
  away, and that owner remains.
- **One change at a time per company.** Every staff change locks the company's row first and
  reads the actor's own roles again under that lock, so two owners demoting each other at the same
  moment run one after the other, and the second is refused.
- **No new legacy role.** `operations_staff_legacy` stays on those who have it, but is not
  offered for invitations or new grants.
- **Platform staff never join a company** with any role (ADR 9): they work through support
  sessions. Checked when inviting and again when accepting.
- An email that is already an active or suspended member is refused: change their roles instead.
- Support sessions never get `staff.manage` or `staff.owners.manage`.

Every change bumps the membership's `permissions_version`. Access is read from the database on
every request (ADR 6), so a suspension or a removed role takes effect on the next request. Writes
under `/admin` are audited like every admin write.

## Consequences

- A company runs its own staff after the platform invites its first owner.
- Branch scopes (Phase 3, next) are set on the same members.
- Still to come: a recent sign-in (and later a second approver) for granting the owner role, with
  the other sensitive actions of Phase 3; invitation email when the outbox exists.
