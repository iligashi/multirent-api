# ADR 15: Private file storage for driver document scans

**Status:** accepted · December 2026 · blueprint ADR-0009 (file storage and signed access) · follows ADR 12

## Context

ADR 12 records drivers' licence and identity details but no pictures of the documents. The
owner's defaults (docs/saas/README.md, "Rental documents and driver checks") allow scans or
photos only when a company turns them on, kept in private storage, reachable through short-lived
access, and deleted 90 days after the rental closes.

The only storage today is for car and blog images: a bucket served to anyone at
`OBJECT_STORAGE_PUBLIC_URL` (a local `uploads/` folder in development, served at `/uploads`).
Nothing private can go there.

## Decision

### Storage

1. **A separate private bucket**, `DOCUMENT_STORAGE_BUCKET`, on the same S3-compatible service,
   region, endpoint and credentials as the image bucket. It must have no public access. The API
   refuses to start in production if it is missing or is the image bucket.
   - In development and tests the files go to a local folder (`DOCUMENT_STORAGE_DIR`, default
     `private-documents` in the content root). Nothing serves that folder.
2. **Object keys carry no personal data:** `tenants/{tenant_id}/scans/{scan_id}`. Who and what a
   scan shows lives only in the database.
3. **Every scan is re-encoded** by the same restricted libvips pipeline as car images (JPEG, PNG,
   WebP or AVIF in; other loaders blocked; pixel count checked first), kept up to 2400 px at
   WebP quality 85 so a licence stays readable. All metadata, GPS included, is dropped. PDFs are
   not accepted: re-encoding is what makes an upload safe to hand back to a browser.

### Access

4. **Scans are served by the API, never by a link to the bucket.** The owner asked for
   "signed, short-lived links"; a link that works for whoever holds it is weaker than one that
   checks who is asking. So the file is read through
   `GET /admin/reservations/{reservationId}/drivers/{driverId}/scans/{scanId}/file`. It needs
   a staff session with `customers.documents.read` in the company, every request is audited
   (the driver routes already audit reads, ADR 12), and the response is sent with
   `Cache-Control: no-store` and `Content-Disposition: inline`. Nothing about the bucket leaves
   the API. The audit holds the response until its row is written, so at most four files are
   served at once; more get 503. Uploads share the image uploads' rate limit and concurrency gate.
5. **Routes** sit under the driver routes and use their permissions:
   - `GET .../drivers/{driverId}/scans`: the list (kind, size, who uploaded it, when);
   - `POST .../drivers/{driverId}/scans`: one file in the `file` field plus a `kind`
     (`licence_front`, `licence_back`, `id_front`, `id_back`, `passport`), with
     `customers.documents.manage`;
   - `DELETE .../scans/{scanId}`, with `customers.documents.manage`.
   - Read-only support sessions have no `customers.documents.read` (ADR 12), so they see no scans.
6. **Companies opt in:** the setting `document_scans_enabled` (off by default) is changed by
   staff with `settings.manage`. While it is off, uploads are refused with 409; scans already
   stored stay readable until retention removes them.

### Retention

7. The daily driver retention job (ADR 12) also deletes the scans of rentals closed more than
   **90 days** ago, unless the driver is on `retention_hold`: the object first, then the row.
   A driver removed from a rental takes their scans with them.
   - The table keeps a row only while its object exists. If a delete fails half way, the row
     stays and the next run tries again.

### Data

`driver_document_scans`: `(tenant_id, id)` keys with composite foreign keys to the driver and
the reservation, plus `kind`, `object_key`, `byte_size`, `sha256`, `uploaded_by` and
`created_at`. At most 10 scans per driver.

## Consequences

- Production needs a second, private bucket and `DOCUMENT_STORAGE_BUCKET` before any company
  turns scans on.
- Viewing a scan always passes through the API, so each view costs API bandwidth; scans are
  small (a few hundred KB) and rarely opened.
- Customers cannot upload their own documents yet; staff take the photos at the counter.
