# 5. Tenant resolution: storefront host or validated staff membership

**Status:** accepted · December 2026 · Blueprint ADR-0003 · §19 Q11 (answered by the owner)

## Context

Every request must run in exactly one tenant (or explicitly in the platform), established by
the server. The owner chose **subdomains first**: each brand gets `{slug}.nexorarent.com`;
custom domains come later (Phase 5).

The browser talks to Next.js on Vercel, which forwards `/api/v1/*` to this API on Railway.
The API therefore sees its own Railway host, not the storefront host, and the Railway URL is
reachable from the internet, so a header such as `X-Forwarded-Host` cannot be trusted as is.

## Decision

Three kinds of request, each resolved once by middleware into an immutable `TenantContext`:

| Request | Resolved from | Then checked |
|---|---|---|
| Storefront (public catalogue, booking, customer auth) | the storefront host, passed by Next.js | host is a verified `tenant_domains` row; tenant and brand are active |
| Staff (`/api/v1/admin/*`) | the staff user's choice of tenant, sent as `X-Tenant-Id` | the user has an **active membership** in that tenant, loaded from the database on each request |
| Platform (`/api/v1/platform/*`) | no tenant | the user has a `platform_staff_assignments` row |

- **Passing the host.** Next.js middleware sets `X-Nexora-Host` to the incoming host and adds
  `X-Nexora-Edge-Key`, a secret shared only by Vercel and Railway. The API reads
  `X-Nexora-Host` only when the key matches (constant-time compare); otherwise the request
  has no storefront tenant and storefront routes return 404. Spoofing the host with a valid
  key would only expose another tenant's public catalogue, and customer tokens are bound to
  their tenant anyway (ADR 4).
- **`tenant_domains`** maps a host to `(tenant_id, brand_id)`. Platform subdomains are
  created verified; custom domains will need DNS verification first (blueprint §11.3).
  Reserved names (`app`, `api`, `www`, `admin`, `platform`, `status`, `mail`, …) cannot be
  slugs.
- **Fail closed.** A tenant-owned endpoint without a resolved tenant returns 404 (storefront)
  or 403 (staff). Endpoint groups declare which kind they are; an endpoint that declares none
  fails a startup check, so nothing runs without a context by accident.
- **Tenant status** is checked after resolution: only `trial` and `active` tenants are served.
  A `suspended` tenant has a closed storefront and no staff access
  ([ADR 9](0009-platform-administration-and-support-access.md)); the rules for its confirmed
  rentals wait for §19 Q8.
- Middleware runs before rate limiting, so limits can be keyed by tenant.

**Rollout.** Until customers had an account per tenant (ADR 4), a resolved host of any tenant
but the initial one was a 404 ("This store is not available yet"): one customer login would
otherwise have worked in every store. Since the contract step of ADR 4 every open tenant's
verified hosts serve its store. A storefront request without `X-Nexora-Host` still belongs to the
initial tenant, so the current site keeps working before the edge sends the header;
`STOREFRONT_REQUIRE_HOST=true` turns that fallback off.

## Consequences

- One code path builds the context; endpoints and repositories only read it.
- Local development uses `*.localhost` subdomains (`drenas.localhost:3000`), which browsers
  resolve without DNS changes. The edge key comes from `api.env`.
- Vercel needs a wildcard domain `*.nexorarent.com` (Phase 1 cutover task).

## Rejected

- **Path prefix `/t/{slug}`:** all tenants would share one origin, so cookies and browser
  storage would be shared too.
- **Trusting `X-Forwarded-Host` without a shared secret:** anyone can call the Railway URL
  directly with any header.
- **Tenant id inside the staff JWT as the authority:** a revoked membership would keep
  working until the token expires (blueprint principle 4). The JWT identifies the user only.
