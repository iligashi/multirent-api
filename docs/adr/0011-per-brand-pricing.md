# 11. Per-brand car prices

**Status:** accepted · December 2026 · follows ADR 3 and ADR 5

## Context

A company can sell under several brands (ADR 3), each with its own domains (ADR 5). Phase 2
starts with the core rental rules, and the first one companies asked for is pricing: the same
car may cost more on a premium brand's site than on a budget brand's. Today a car has one
`price_per_day` (and an optional `price_per_week`) for every brand.

Here "brand" always means the company's storefront brand (`brands`), never a car's make
(`cars.brand`, for example Toyota).

## Decision

### Data

`brand_car_prices (tenant_id, brand_id, car_id, price_per_day, price_per_week)`, primary key
`(tenant_id, brand_id, car_id)`, with composite foreign keys to `brands (tenant_id, id)` and
`cars (tenant_id, id)`. A row is an override; with no row the brand sells the car at the car's
own prices. So a company with one brand, or a brand that never sets prices, works as before.

`reservations.brand_id` (nullable, composite foreign key) records which brand sold a booking.
It is NULL for bookings made by staff and for host-less requests.

### Which brand a request is for

- With `X-Nexora-Host` the storefront filter already finds the host's brand (ADR 5); it now keeps
  the brand id next to the tenant id, and handlers read it as `RequestTenant.BrandId`.
- Without a host (the single-company site, local development) there is no brand and the car's
  own prices apply. No brand is guessed.
- Staff routes have no brand. Staff price previews take an optional `brand_id`, checked to belong
  to the staff member's company.

The brand never comes from the request body or an unchecked header, the same rule as the tenant.

### Where the price is applied

The effective day price is `COALESCE(bp.price_per_day, c.price_per_day)` and the week price
follows the same override when a brand row exists (a brand row with no week price means no week
price). It is applied in one place per read path:

- car lists, featured cars and car pages (including the price filter and price sort),
- the reservation total, read under the same car lock as before, so a booking always charges the
  price of the brand whose site it was made on,
- the staff price preview.

Seasonal multipliers and pricing rules apply on top of the brand price, unchanged.

### Managing prices

`GET /admin/pricing/cars/{carId}/brands` (pricing.read) lists the company's brands with each
one's override, if any. `PUT /admin/pricing/cars/{carId}/brands/{brandId}` and `DELETE`
(pricing.manage) set or clear one; `GET /admin/pricing/calculate` takes an optional `brand_id`. Both are company-scoped by the composite keys, so a brand or car of another
company is a 404, and every write is in `admin_audit_log` like every other admin write.

## Consequences

- A price shown on a brand's site is the price charged on that site.
- Reports can split revenue by brand from `reservations.brand_id`.
- Car list queries gain one indexed LEFT JOIN on the primary key.
- Old bookings keep `brand_id` NULL; nothing is back-filled.
