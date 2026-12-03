# ADR 14: Locations become branches, managed by each company

**Status:** accepted · December 2026 · data ownership map (`locations` → `branches`) · follows ADR 7

## Context

A booking's pick-up and return points live in `locations`, a table from the Express app. Its
rows come only from `seed`, which runs for the first company. A company created on the
platform (ADR 9) therefore has no pick-up points, and its storefront cannot take a booking:
`POST /reservations` refuses any location that is not the company's own and active. No screen
lets staff add, change or close one.

The data ownership map names the table `branches`: the places a company rents from. Branch
scopes for staff (Phase 3) and a car's home branch build on it.

## Decision

1. **Rename the table** (`018_branches.sql`): `RENAME TABLE locations TO branches`. Its
   composite foreign keys (`reservations` pick-up and return, ADR 7) follow the table.
   - A view `locations` over `branches` keeps an API instance still running the old code
     working while a deploy rolls out, since `migrate` runs before the new code serves. It
     needs the migration account to hold `CREATE VIEW`. A later contract migration drops it.
   - `reservations.pickup_location` and `dropoff_location` keep their names. They are the
     pick-up and return *location* of a booking, which is a branch; renaming them would change
     the booking API's JSON and every idempotency fingerprint (ADR 13) for no gain.
2. **Routes.**
   - `GET /branches` (storefront) and `GET /admin/branches` list them; the response key is
     `branches`. `GET /locations` and `GET /admin/locations` stay as aliases with the old
     `locations` key until every client has moved, then go with the view.
   - `GET /admin/branches` lists every branch, active or not, with `reservations.read`: the
     new-booking form needs it and branch details are not sensitive.
   - `POST /admin/branches` and `PUT /admin/branches/{id}` need `settings.manage`, like the
     company's other settings. A PUT replaces the branch's fields.
   - No delete: bookings point at their branches. A closed branch is set inactive, which takes
     it out of the storefront and the booking checks at once.
3. **Fields:** name (1–200 characters, unique per company, case-insensitive), address, city,
   latitude (−90 to 90) and longitude (−180 to 180), active.

## Consequences

- A new company adds its branches in the admin panel before its storefront can take bookings.
- Deactivating a branch does not change existing bookings that use it.
- A car's home branch and the branches a brand offers came in [ADR 16](0016-car-and-brand-branches.md).
  Still to come: staff branch scopes (Phase 3).
