# ADR 20: Bulk actions in the admin

**Status:** accepted · December 2026 · follows ADR 6, ADR 18 and the admin audit log

## Context

Staff change records one at a time: confirming a morning's bookings, taking a row of cars out of
service, approving a page of reviews or clearing the inbox means one click and one request each.

## Decision

Four routes apply one change to many records of the company:

| Route | Body | Permission | Each id as |
| --- | --- | --- | --- |
| `POST /admin/reservations/bulk/status` | `ids`, `status`, optional `admin_notes` | `reservations.manage` | `PUT /admin/reservations/{id}/status`, notification included |
| `POST /admin/cars/bulk/availability` | `ids`, `is_available` (`true` or `false`) | `fleet.manage` | the car's availability, set rather than toggled |
| `POST /admin/reviews/bulk/approval` | `ids`, `approved` (`true` or `false`) | `reviews.moderate` | `PUT /admin/reviews/{id}/approve` or `/reject` |
| `POST /admin/messages/bulk/read` | `ids` | `messages.update` | `PUT /admin/messages/{id}/read` |

- `ids` is a list of 1 to 100 ids; repeats are dropped. A malformed body is refused (400) before
  anything changes.
- **Each id is answered on its own:** `{ "results": [{ "id", "ok", "error" }], "done": n }`, 200.
  One refused id does not stop the others; there is no all-or-nothing transaction, as each id
  already runs in its own (booking changes lock their car, ADR 13).
- Another company's id, or one that does not exist, is "… not found", as on the single route,
  and its row is not touched. A member limited to some branches (ADR 18) changes only bookings and
  cars of their branches; review and message routes stay closed to them, like the single ones.
- Once started, a batch runs to the end even if the client hangs up, so the audit row (one per
  request) matches what changed: the change, the ids done and how many failed.

## Consequences

- The admin app can select rows and act on them in one request.
- The cross-tenant matrix lists these routes as exempt, because each answer echoes the ids sent;
  `BulkActionsApiTests` sends the other company's ids and checks its rows are unchanged.
- A batch of 100 runs 100 changes in turn; that is enough for one page of the admin's tables.
