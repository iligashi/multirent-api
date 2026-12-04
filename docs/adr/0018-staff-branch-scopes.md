# ADR 18: Staff can be limited to some branches

**Status:** accepted · December 2026 · Phase 3 · follows ADR 6, ADR 14 and ADR 17

## Context

A company with several branches wants a desk agent in one city to see that city's bookings and
nothing else. Roles (ADR 6) say *what* someone may do; nothing says *where*. Migration 007 created
`membership_branch_scopes` for this, but nothing read or wrote it.

## Decision

### What a scope is

- A member's scope is the set of branches in `membership_branch_scopes`. **No rows means the whole
  company**, as for every member today. The rows now point at real branches of the same company
  (migration 021).
- **Owners are never scoped.** Setting branches on an owner is refused, granting the owner role
  clears them, and an owner's rows (if any) are ignored when access is read.
- Support sessions (ADR 9) always cover the whole company.
- The scope is read from the database on every request with the roles (ADR 6), so a change takes
  effect on the next request.

### Deny by default

A route behind `RequireStaff` is open to scoped staff only when it is marked branch-aware.
Every other route refuses them with 403 "Your access is limited to some branches". A new route
is therefore closed to scoped staff until someone decides how it filters by branch. Branch-aware
now:

| Area | Rule for a scoped member |
| --- | --- |
| `GET /admin/reservations`, `GET /admin/reservations/calendar` | Only bookings picked up or returned at one of their branches; the calendar shows the cars of those bookings and the cars based at their branches. |
| `POST /admin/reservations` | The pickup or the return branch must be one of theirs. |
| `/admin/reservations/{id}/…` (status, extend, invoice, drivers, document scans) | The booking must be picked up or returned at one of their branches; otherwise 404, as for another company's booking. |
| `GET /admin/branches` (and `/admin/locations`) | Only their branches. |
| `GET /admin/extras`, `GET /admin/cars` (the list) | Unchanged: the company's extras and its cars as the public store lists them, needed to book (a car can be picked up at any branch). `GET /admin/cars?scope=mine` lists only the cars based at their branches. |
| `/admin/cars/{id}` and its writes (edit, toggle, deactivate, images) | Only cars whose home branch (ADR 16) is one of theirs; otherwise 404. A car without a home branch belongs to the whole company. |
| `POST /admin/cars`, `PUT /admin/cars/{id}` | `home_branch_id` must be one of their branches: they cannot add a car elsewhere, move one away or untie it from every branch (400). |
| `GET /admin/deliveries`, `GET /admin/deliveries/reservations` | Only deliveries, and bookings to deliver, picked up or returned at their branches. |
| `POST /admin/deliveries`, `/admin/deliveries/{id}/…` | The booking must be in their scope: 400 "Reservation not found" on create, 404 for another delivery. |
| `GET /admin/deliveries/drivers` | Unchanged: the company's drivers, any of whom can take a delivery. |
| `GET /admin/dashboard` | Figures of their branches: revenue, active bookings and statuses of bookings picked up or returned there, cars based there, and new customers who booked there. |

Revenue, customers, expenses, maintenance, pricing and the rest stay closed to scoped staff until
each gets its own rule; the admin app hides them.

### Setting a scope

`PUT /admin/staff/{membershipId}/branches` with `{ "branch_ids": [...] }` (`staff.manage`):
replaces the member's branches; an empty list gives back the whole company. The rules of ADR 17
apply: nobody changes their own scope, owners are changed only by owners (and cannot be scoped),
and the change runs under the company lock. Every id must be a branch of the company (400
otherwise). The staff list returns each member's `branch_ids`, and `GET /auth/staff/access` returns
them per company so the app can show only what the member can open.

## Consequences

- A company can give a desk agent one branch's bookings and nothing else.
- Routes are closed to scoped staff until they are made branch-aware, so forgetting a route fails
  safe. The cross-tenant matrix tests list each staff route; the scope tests list the branch-aware
  ones.
- Still to come: revenue, customers, expenses, maintenance and the other areas for scoped staff.
