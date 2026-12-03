# 13. Booking concurrency: one rule for a car's time, retries, holds and turnaround

**Status:** accepted · December 2026 · blueprint ADR-0006 · follows ADR 7 and ADR 12

## Context

A car can be rented only once at a time. Every write path (storefront booking, staff booking,
status change, extension) already takes a per-car named lock (`GET_LOCK`), locks the car row and
looks for overlapping bookings before writing, so two requests for one car take turns. What was
missing is everything around that rule:

- **Retries.** A double click, a slow network or a proxy retry sends the same booking twice. The
  second request meets the first booking and gets 409, so a customer who did book sees an error.
- **Pending forever.** A storefront booking starts `pending` and holds the car until staff answer.
  Unanswered, it blocks the car indefinitely.
- **No turnaround.** Nothing keeps time free between a return and the next pick-up for cleaning
  and inspection.
- **Several copies of the rule.** The overlap SQL and the list of statuses that hold a car were
  written out in four places, so they could drift apart.

## Decision

### One occupancy rule

`CarOccupancy` (Infrastructure) is the only place that says whether a booking holds a car's time.
Every write path and both read paths (availability check, blocked periods) use it. A booking holds
its car when it is `confirmed` or `active`, or `pending` with a hold that has not expired. Two
bookings clash when one starts before the other ends plus the company's turnaround time, in
either order:

```
existing.pickup < new.dropoff + turnaround  AND  existing.dropoff + turnaround > new.pickup
```

The bounds are computed in C# so the query stays a range scan on the reservation's dates.

### Pending bookings expire after 24 hours

A `pending` booking gets `hold_expires_at = now + 24 h` (UTC). Once it has passed, the booking
no longer holds the car, whether or not the expiry job has run yet, so availability never
depends on job timing. A job every five minutes marks those bookings `expired` (a new status), so
staff and customers see why. Confirming clears the hold; setting a booking back to `pending`
starts a new one. Staff may still confirm an expired booking: the overlap check runs as for any
status change. Existing pending bookings get a fresh 24 hours from the migration, not from their
creation, so staff are not surprised by a mass expiry on deploy. The owner chose 24 hours
(December 2026).

### Idempotent booking requests

`POST /reservations` and `POST /admin/reservations` accept an optional `Idempotency-Key` header
(8 to 100 characters of letters, digits, `-` and `_`). The key, a SHA-256 of the booking request
and who sent it (customer, staff member or guest) are stored in `reservation_requests` in the
same transaction as the booking, under the car lock:

- same key, same request, same sender: the original booking is returned again (201, with
  `Idempotent-Replayed: true`); nothing new is written;
- same key, different request: 422 `idempotency_key_reused`;
- keys are kept for 24 hours; the expiry job deletes older ones.

The key is bound to the sender so nobody can use another person's key to read their booking.
The storefront and the admin booking form send a new key for each distinct booking they submit
and reuse it when the same booking is sent again.

### Turnaround time per company

`turnaround_minutes` in the company's settings (0 to 1440, default 0) is kept free after every
booking. It is read inside the car lock, so a change applies to the next booking. Blocked periods
shown to customers are widened by it, so the date picker does not offer a time that would be
refused. The owner chose a setting that starts at 0 (December 2026).

### No database trigger

MySQL has no exclusion constraint. A trigger that re-checks overlaps would need `SUPER` or
`log_bin_trust_function_creators` on managed hosts, and could only be correct by taking the same
locks the code already takes. The guarantee stays in code: every path goes through
`CarOccupancy` under the car lock, and a CI test sends many bookings for one car at once and
requires exactly one to succeed, for storefront and staff bookings mixed.

## Consequences

- A retried booking returns the booking it already made instead of an error.
- An unanswered storefront booking frees the car after a day; staff see it as `expired`.
- Companies can keep time between rentals without changing any booking.
- The overlap rule exists once; a new write path must use `CarOccupancy` and the car lock.
- Customer notifications for an expiry wait for the jobs and outbox work (blueprint ADR-0010).
