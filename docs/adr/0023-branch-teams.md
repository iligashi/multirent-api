# ADR 23: Branch managers run their own team

**Status:** accepted · December 2026 · Phase 3 · builds on ADR 17 and ADR 18

## Context

Staff are managed with `staff.manage` (ADR 17), which only owners and administrators hold. A
branch manager runs a branch day to day but cannot invite the agent who starts on Monday, or
suspend one who leaves: they have to ask an owner. Giving them `staff.manage` would hand them the
whole company's staff, including administrators and the right to make more administrators.

## Decision

### Who is on a manager's team

A new permission, `staff.branch.manage`, held by `branch_manager` (and by owners and
administrators, who hold every permission they may give). A manager's **branches** are their
branch scope (ADR 18), or every branch of the company when they are not limited. Their **team**
is every member who:

- is not the manager;
- is limited to one or more branches, all of them the manager's (a member who works across the
  whole company is never on a branch team);
- holds only roles the manager **may give**.

A manager may give a standard role when it grants nothing they lack and none of the reserved
permissions: `staff.manage`, `staff.owners.manage`, `staff.branch.manage`, `billing.manage` and
`support_sessions.view`. So a branch manager can never make an owner, an administrator or
another branch manager; today they give accountant, auditor, customer support agent, delivery
driver, fleet manager, fleet technician, operations manager and reservation agent.

All of it is decided in the repository, under the company lock that every staff change takes,
from the manager's membership as it is then: a manager whose role was taken away a moment ago is
refused (403), not served from the request's older view.

### Routes

`/admin/team`, with `staff.branch.manage`, branch-aware (so scoped managers reach it). It mirrors
`/admin/staff`:

- `GET /`: the team, the team's open invitations, the roles the manager may give and their
  branches.
- `POST /invitations` with `{email, role_key, branch_ids}`: `branch_ids` is required and must be
  the manager's branches.
- `DELETE /invitations/{id}`, `PUT /{membershipId}/roles`, `/status`, `/branches`.

Anyone off the team, the company's other members included, is **not found** (404), as another
company's member would be. The manager changing themselves is refused as in ADR 17 (409).

### Invitations carry branches

`invitation_branch_scopes` (migration 024) holds the branches an invitation gives; none means the
whole company. On accept:

- a new member, or one coming back after removal, starts with exactly those branches;
- an **active** member is refused (409) when the invitation names branches, since accepting it
  would either drop the limit or narrow access they already have. The invite route already
  refuses a current member; this covers someone who joined after being invited.

`POST /admin/staff/invitations` takes optional `branch_ids` too, so owners and administrators can
invite straight into a branch. An owner invitation with branches is refused (owners are never
limited, ADR 18).

Inviting an email that already has an open invitation replaces it (ADR 17). A branch manager may
replace only invitations of their own team; one an owner or administrator sent to the whole
company, or to other branches, is refused (409) and stays as it was.

### Support sessions

A write support session never gets `staff.branch.manage`, as it never gets `staff.manage`
(ADR 9): platform staff do not change a company's people.

## Consequences

- A manager runs hiring and leaving at their branches without an owner, and cannot widen
  anyone's access past their own.
- A member limited to two branches, one of them another manager's, belongs to neither team: only
  someone with `staff.manage` changes them. Simple and safe; shared teams can come later if asked.
- Owners and administrators see every invitation with its branches in `/admin/staff`.
- `BranchTeamApiTests`, `CompanyStaffTests` and the cross-tenant matrix cover it.
