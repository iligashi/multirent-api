# Migration plan: Express → ASP.NET Core

The Next.js frontend in [nexorarent](https://github.com/iligashi/nexorarent) talks to
one base URL (`NEXT_PUBLIC_API_URL`). Routes move to this API one group at a time,
while both backends share the same MySQL database.

## How traffic is split

Next.js rewrites send each route group to the backend that owns it. The browser only
sees the frontend's own domain, so the `refreshToken` cookie stays first-party (no
third-party cookie problems in Safari) and no CORS is needed in production.

```ts
// client/next.config.ts in the nexorarent repo
const DOTNET_API = process.env.DOTNET_API_URL;   // e.g. https://nexorarent-api.up.railway.app
const EXPRESS_API = process.env.EXPRESS_API_URL; // e.g. https://nexora-rent-production.up.railway.app

async rewrites() {
  return [
    // Moved to .NET
    { source: '/api/v1/cars/:path*', destination: `${DOTNET_API}/api/v1/cars/:path*` },
    // Everything else stays on Express until it moves
    { source: '/api/v1/:path*', destination: `${EXPRESS_API}/api/v1/:path*` },
  ];
}
```

Then set `NEXT_PUBLIC_API_URL=/api/v1` on Vercel. Rolling a group back is a one-line change.

## Order

| # | Route group | Status | Notes |
|---|---|---|---|
| 1 | `GET /cars`, `/cars/featured`, `/cars/:slug`, `/cars/:id/availability` | ✅ done | Read-only, highest traffic |
| 2 | `GET /auth/me` | ✅ done | Proves Express tokens validate here |
| 3 | `GET /locations`, `/extras`, `/blog`, `/blog/:slug` | ✅ done | Read-only. `POST /reviews` is a write and moves with step 4 |
| 4 | `/reservations` (create, mine, get, cancel), `POST /reviews` | ✅ done | Same per-car `GET_LOCK` and row locks as Express, so both can take bookings at once |
| 5 | `/auth/*`: register, login, refresh, logout, logout-all, profile, loyalty | ✅ done | Same bcrypt hashes, JWTs, `refreshToken` cookie and `refresh_token_sessions` rows, so a session moves freely between the two APIs |
| 6a | Admin foundation and `/admin/reviews` | ✅ done | Role checks (`requireAdmin`, `requireManager`), and the audit log: every successful admin write gets an `admin_audit_log` row before the response, or a 500 if that row cannot be written |
| 6b | `/admin/pricing`, `/loyalty`, `/notifications`, `/expenses`, `/maintenance`, `/deliveries` | ✅ done | Self-contained groups on their own tables |
| 6c | The rest of `/admin` (dashboard, reservations, cars and images, customers, messages, blog, settings, invoices), `/upload` and `/contact` | ✅ done | Admin reservation writes take the same `GET_LOCK` as customer bookings; images go to object storage |
| 7 | Retire Express | ✅ done (migrations and seed here, nexorarent#24 removed `server/`) | `migrate` and `seed` commands of this API replace Express's `db:migrate` and `db:seed`; then the frontend routes everything here and Express is removed |

## Rules while both run

- **Same database, same schema.** Since step 7 the migrations live in this repo
  (`dotnet NexoraRent.Api.dll migrate`); Express runs on that schema until it is removed.
- **Same secrets.** `JWT_SECRET` must match so access tokens work on both sides.
- **Same JSON.** Every moved route keeps its URL, status codes, error messages and
  snake_case response shape. The integration tests pin that contract, and the parity
  tests prove it against the real Express API (see below).
- **Shared locks for shared writes.** Customer bookings move in step 4, while admin
  bookings, status changes and extensions stay on Express until step 6. Until then both
  APIs write `reservations`, so both take the same MySQL `GET_LOCK`
  (`nexorarent:reservation:{carId}`) and lock the car and overlapping rows in a
  transaction. A parity test books one car on both APIs at once and expects one booking.

## Parity tests

`tests/NexoraRent.ParityTests` sends the same requests to both APIs, running on one
database, and fails on any difference in status code or JSON body. The comparer only
accepts the representation differences listed below (numbers, booleans, timestamp
milliseconds); a missing key, an extra key or a changed value fails the test.

CI runs them in the `parity` job: MySQL 8.4, this API's `migrate` and `seed`, then
`Sql/fixtures.sql` for blog posts and a booking. Every new route group adds its requests
to `ParityTests.cs` before its rewrite is switched on.

To run them locally, start both APIs on the same database and set the URLs:

```bash
PARITY_EXPRESS_URL=http://localhost:4000 PARITY_DOTNET_URL=http://localhost:5080 \
  dotnet test --project tests/NexoraRent.ParityTests
```

Express reads `DATETIME` values as UTC (mysql2 `timezone: 'Z'`). Versions before that
used the Node process time zone, so with an older Express start it with `TZ=UTC`.

### Write routes

`WriteParityTests` sends each write to Express, puts the database back the way it was,
sends the same write to .NET, and compares the responses and the stored rows (generated
ids, booking numbers and timestamps excepted). They also book the same car on both APIs at
the same moment and expect exactly one booking, which proves the two share the lock.

They need two more variables: `PARITY_JWT_SECRET` (the `JWT_SECRET` both APIs use, to sign
customer tokens) and `PARITY_DB` (a connection string to their database). Use a separate
database with the Express migrations, seed and `Sql/fixtures.sql`, never your development
data. Express allows 20 requests to `/reservations` per IP every 15 minutes and the suite
sends 18, so restart Express before running it twice in a row.

## Known differences from Express

| Area | Express | This API | Why |
|---|---|---|---|
| Numbers | `DECIMAL` columns as strings (`"35.00"`) | JSON numbers (`35.0`) | Matches the client's TypeScript types; `Number()` in the client handles both |
| Booleans | `0` / `1` | `true` / `false` | Same reason |
| `limit` (cars, blog) | Unbounded | Clamped to 1–100 | Prevents very large pages |
| Search | `%` and `_` act as wildcards | Treated as literal text | Predictable search |
| 4xx messages in production | Replaced with "Internal server error" by the error handler | Real message | Client can show a useful error |
| `requestId` in error bodies | Only when the error goes through `next(err)` | On every error body, equal to the `X-Request-Id` header | Every reported error can be found in the logs. Parity tests skip this key, since each server generates its own id |
| Booking errors in production (409 "Car is not available", ...) | Replaced with "Internal server error" by the error handler | Real message | Same reason as the row above; the booking page can say why |
| Malformed JSON body | 400 with the parser's message | 400 "Request body is not valid JSON" | Parser messages differ per runtime |
| Clearing the refresh cookie (logout, bad refresh) | Express 4 `clearCookie` with `maxAge` sets an **empty cookie that lasts 7 days** | Expires the cookie (`expires=1970`) | The cookie is really gone. Both sides treat an empty cookie as no token, so the client sees no difference |
| Session times | `CURRENT_TIMESTAMP` (MySQL session time zone) | `UTC_TIMESTAMP()` | `expires_at` is written in UTC by both APIs, so comparing in UTC stays right whatever time zone MySQL runs in |
| Sign-in with an unknown email | Answers at once | Runs one bcrypt check first | Same 401 either way, but the response time no longer tells whether an account exists |
| `PUT /admin/reviews/:id/reply` with a non-string `admin_reply` | 500 (`trim` is not a function) | 400 "admin_reply is required" | A bad body is the client's error |
| `page` / `limit` on admin lists | Unbounded; a non-number makes the query fail | Page at least 1, limit clamped to 1–100 | Same rule as the public lists |
| Two sign-ups with one email at the same moment | The second hits the unique key and returns 500 | 409 "Email already registered" | The unique key decides, and the loser gets the normal answer |
| `POST`/`PUT /admin/pricing/rules` with an unknown `type`, a `multiplier` outside 0–99.99, a bad date, or an unknown `car_id` | MySQL rejects the row and the answer is 500 | 400 with the field's message ("Car not found" for the car) | A bad body is the client's error |
| `conditions` sent as a string | Stored as a JSON string, so the rule never applies | 400 "conditions must be an object" | Such a rule silently did nothing; the admin page now has to send an object |
| `PUT /admin/pricing/rules/:id` for a missing rule | 200 with `{}` | 404 "Pricing rule not found" | The client can tell the rule is gone |
| `GET /admin/pricing/calculate` with an unreadable date or a missing car | 500 (`NaN` dates, or reading `price_per_day` of undefined) | 400 "pickup_date and dropoff_date must be dates" / 404 "Car not found" | Same reason |
| `PUT /admin/loyalty/accounts/:id/adjust` with `points` that is not a whole number, is 0, or is beyond ±1,000,000 | `parseInt` keeps the leading digits (`2.5` → 2, `"0"` logs a 0-point change); text that is not a number is a 500 | 400 ("points required" for 0) | A typo cannot move points silently |
| Two point adjustments to one account at the same moment | Read, add and write back separately, so one can be lost | The account row is locked for the change, so both count | Points are money to the customer |
| `PUT /admin/loyalty/rewards/:id` for a missing reward | 200 with `{}` | 404 "Reward not found" | Same as pricing rules |
| A loyalty write with an unknown `type`/`min_tier`, a non-positive `value`/`points_cost`, or a description over the column size | MySQL rejects it and the answer is 500 | 400 with the field's message | A bad body is the client's error |
| `POST /admin/notifications/send` with a `reservation_id` that does not exist | Fills the template without the booking, then the log row fails its foreign key: 500 | 404 "Reservation not found", nothing logged | The admin sees the booking id is wrong |
| `POST /admin/notifications/send` for a booking | The log row has no `user_id`, so the log shows no customer name for it | The booking's customer is logged | The log says who was messaged |
| `POST /admin/notifications/send` with a non-text `type` or `recipient` | `recipient.replace` throws: 500 (a numeric `type` found no template: 200 `success: false`) | 400 "… must be text …" | A bad body is the client's error |
| `PUT /admin/notifications/templates/:id` for a missing template, or with `template_body` empty or null | 200 with `{}`, or MySQL rejects NULL: 500 | 404 "Template not found" / 400 | Same as the other admin groups; a blank template would send empty messages |
| `GET /admin/notifications/log` `page`/`limit` | Unbounded; a non-number makes the query fail | Page at least 1, limit clamped to 1–100 (default 30) | Same rule as the other admin lists |
| `POST`/`PUT /admin/expenses` with an unknown `car_id` or `category`, an `amount` that is not a number or beyond ±99,999,999.99, or an `expense_date` that is not `YYYY-MM-DD` | MySQL rejects the row (500); `parseFloat` keeps the leading digits of `"12abc"` | 400 ("Car not found" for the car) | A bad body is the client's error |
| Order of expenses on the same day, and of equal totals in `/admin/expenses/summary` | Left to MySQL, so pages can overlap | Broken by id (category for the totals) | Stable pages |
| `/admin/expenses` `page`/`limit` | `parseInt`, unbounded; a non-number makes the query fail | Page at least 1, limit clamped to 1–100 (default 20) | Same rule as the other admin lists |
| `PUT /admin/maintenance/records/:id/complete` | Reads the record, then updates it and inserts the expense outside a transaction; two requests at once can both complete it and add two expenses | One transaction with a row lock: the second request gets 400 "Record is already completed", and only one expense is added | A cost is recorded once |
| `/admin/maintenance` writes with an unknown `car_id` or `maintenance_type_id`, a non-number `cost`/`mileage_at_service`/interval, a bad `status`, or a `scheduled_date` that is not `YYYY-MM-DD` | MySQL rejects the row (500 with the SQL error) | 400 ("Car not found" / "Maintenance type not found" for the references) | A bad body is the client's error |
| `POST /admin/maintenance/types` with `interval_days`/`interval_km` sent as the text `"0"` | Stored as 0 (`"0"` is truthy in JavaScript), while the number 0 is stored as null | Null either way | 0 means no interval |
| `cost`, `mileage_at_service`, `interval_days`, `interval_km` sent as `null` on a `PUT` | Stored as null | Same; negative values are refused | Clears the value on purpose |
| Order of maintenance types with the same name, and of records on the same date (lists and alerts) | Left to MySQL | Broken by id | Stable pages |
| `/admin/maintenance/records` and `/car/:carId` `page`/`limit` | `parseInt`, unbounded | Page at least 1, limit clamped to 1–100 (default 20) | Same rule as the other admin lists |
| `GET /admin/deliveries/reservations` | Always 500: it selects `r.return_date`, which `reservations` does not have | 200; `return_date` is the booking's `dropoff_date` | The route works |
| `POST /admin/deliveries` with a `driver_id` of a customer | Assigned (any user id is taken) | 400 "Driver not found"; only the users `GET /drivers` lists (staff, driver, manager, owner) can be given a delivery | A customer cannot be a driver |
| `POST /admin/deliveries` with an unknown `reservation_id` or `driver_id`, a bad `type`, or coordinates that are not numbers or out of range | MySQL rejects the row (500 with the SQL error) | 400 ("Reservation not found" / "Driver not found" for the references) | A bad body is the client's error |
| `POST /admin/deliveries/:id/location` with `lat`/`lng` out of range, a negative `speed`, or a `heading` above 360 | Stored if MySQL takes it, else 500 | 400 | A position must be on the map |
| `POST /admin/deliveries/:id/location` | Reads the delivery's driver, then inserts | One `INSERT … SELECT`, so the position is filed under the driver the delivery has at that moment | No gap between the read and the write |
| Order of deliveries made in the same second, drivers with the same first name, reservations with the same pickup, and positions sent in the same second | Left to MySQL | Broken by id | Stable lists |
| `/admin/deliveries` `page`/`limit` | `Number()`, unbounded; a non-number makes the query fail | Page at least 1, limit clamped to 1–100 (default 20) | Same rule as the other admin lists |
| `GET /admin/customers/:id` for a staff, manager or owner account | Returned like a customer | 404 "Customer not found" | The customer pages only show customers |
| `PUT /admin/messages/:id/read` for a message that does not exist | 200 "Marked as read" | 404 "Message not found" | Same rule as the other admin writes |
| `PUT /admin/settings` | One `INSERT` per key, so a failing key leaves the earlier ones saved; a key over 100 characters is a 500 | One transaction; keys must be 1 to 100 characters, at most 100 settings per request and 65,535 characters of JSON per value (400) | All or nothing, and a bad key is the client's error |
| `POST /contact` with a `phone` over 30, `subject` over 300 or `email` over 255 characters | zod accepts it and MySQL rejects it (500) | 400 "Validation failed" with a "Too big" issue for the field | The column limits are checked up front |
| Order of customers who signed up in the same second, messages sent in the same second, revenue categories and top cars with the same revenue, and the dashboard's status groups | Left to MySQL | Broken by id (category, status) | Stable lists |
| `/admin/customers` `page`/`limit` | `Number()`, unbounded; a non-number makes the query fail | Page at least 1, limit clamped to 1–100 (default 20) | Same rule as the other admin lists |
| `GET /admin/dashboard` and `GET /admin/revenue` | Six and three queries | One round trip each (`QueryMultiple`) | Fewer round trips; same figures |
| Text over 65,535 bytes for a `TEXT` column (notes, descriptions, templates, the contact message), e.g. multibyte text under 65,535 characters | MySQL rejects it (500) | 400; `TEXT` fields are measured in UTF-8 bytes (`BodyReader.TextColumnBytes`) | The column holds bytes, not characters |
| `PUT /admin/reservations/:id/status` to `completed` more than once | Earns the booking's loyalty points again each time, after the change and outside its transaction; the response shows the booking before the points | Earns them once (only while `loyalty_points_earned` is 0), in the status change's transaction; the response shows the points; a booking under 1 € earns nothing | No double points; the account and the booking never disagree |
| `PUT /admin/reservations/:id/status` with `admin_notes` that is not text, or over 65,535 bytes | Stores a number; other values or longer text fail in MySQL (500) | 400 "admin_notes must be text of at most 65535 bytes" | Same text rule as the other admin writes |
| `PUT /admin/reservations/:id/extend` with `extra_days` as an array of more than one item or nested arrays | `Number()`: `[[3]]` is 3 | 400 "Please provide a valid number of days (1-365)"; numbers, text, `true` and one-item arrays convert as in JS | Only real day counts are accepted |
| `GET /admin/reservations/:id/invoice` file | pdfkit: compressed content, kerned text, an info dictionary | A small built-in PDF writer (`Core/Documents`): the same layout, fonts (standard Helvetica, AFM widths from pdfkit) and colours, uncompressed and without kerning | No PDF dependency; the page looks the same, the bytes differ |
| An invoice with more extras than fit above the footer | pdfkit jumps to a new page on the first row past the bottom margin and draws the rest off the page | The pricing table continues on a new page under a repeated header, and the totals stay together | Every row is readable |
| Invoice characters outside WinAnsi (e.g. `ć`, emoji) | pdfkit writes the raw character code, which garbles the line | `?` | Standard fonts only hold WinAnsi |
| `GET /admin/reservations/calendar` | One query for the cars, then one per car | Two queries, grouped in memory | No N+1; same response |
| `/admin/reservations` `page`/`limit`, and the order of bookings made in the same second (also cars with the same brand and model in the calendar) | `Number()`, unbounded (a non-number page fails the query); left to MySQL | Page at least 1, limit clamped to 1–100 (default 20); broken by id | Same rule as the other admin lists |
| `POST`/`PUT /admin/cars` bodies | Not checked; a bad enum, an over-long text or a non-number is a 500 from MySQL | Checked: enums, text lengths of the columns, years 1900–2100, seats and doors 1–100, money 0–99,999,999.99 (`price_per_day` above 0), `features` a list of at most 50 texts of 1–100 characters, `is_featured` true or false. 400 with the field | The same rule as the other admin writes |
| Empty form fields on `/admin/cars` (`""`) | Stored as sent: `horsepower: ""` fails, `license_plate: ""` takes the unique key (a second car fails) and on `PUT` wipes the plate | `""` is no value: `NULL` on create, unchanged on `PUT` (like a missing or null field, which `COALESCE` keeps in both) | The admin form sends `license_plate: ""` on every save |
| A car with a taken slug (brand, model, year), plate or VIN | 500 with the SQL error | 409 naming what is taken | A client error, not a server one |
| `features` in the `POST`/`PUT /admin/cars` answer | The stored JSON text on MariaDB (an array on MySQL 8) | Always a list, as `GET` returns it | One shape for the client |
| `POST /admin/cars/:id/images/url` | Any truthy `url` (`javascript:` too); an unknown car is a 500 (foreign key); the count and insert are separate queries | `http(s)://` or a path starting with `/`; an unknown car is 404; the new image goes after the highest `sort_order` (Express uses the count, which repeats an order after a delete); one transaction with the car row locked | The URL ends up in an `img src`; new images always go last, also when two are added at once |
| Order of a car's images with the same `sort_order` | Left to MySQL | Broken by `created_at`, then id | Stable galleries |
| A new database's data (`migrate`) | `db:migrate` inserts `003_local_data.sql`: a local snapshot with three user accounts (one an owner) and their password hashes, reservations and messages | The snapshot is not a migration here; `seed` adds the starter cars, locations, extras and settings | No fabricated customers or a known owner login in a new install. Databases that applied 003 keep it |
| Rate limits | Kept in Redis in production (`REDIS_URL`), shared by all instances | Kept in the process's memory | Run one API instance; a shared store is a follow-up for running several |
| AVIF uploads (`/upload`, `POST /admin/cars/:id/images`) | Refused with "Only JPEG, PNG, WebP, and AVIF images are allowed": sharp reports AVIF as `heif`, which is not in its list | Accepted (HEIF with AV1 compression); HEIC is still refused | The message promises AVIF |
| A file whose content is another format than its type says (a GIF sent as `image/png`) | "Only JPEG, PNG, WebP, and AVIF images are allowed" (sharp reads the GIF, then refuses its format) | "Uploaded file is not a valid supported image": only the JPEG, PNG, WebP and HEIF loaders of libvips may run on an upload | Untrusted files never reach the other decoders |
| Upload errors in production | Every message, the 400s and 413s too, is replaced by "Internal server error" | The real message ("File too large", "No file uploaded", ...) | The client can say what went wrong |
| A multipart body with no parts at all | 500 "Malformed part header" (busboy) | 400 | A client error |
| Uploaded car images' `sort_order` | The count of the car's images | After the highest `sort_order`, as for images added by URL | No repeated order after a delete |
| `POST`/`PUT /admin/blog` bodies | Not checked: no title is a 500 (`title.toLowerCase`), no content a 500 from MySQL, an empty title is stored | Checked: title 1–300 characters, content up to a `TEXT`, excerpt up to 500, `is_published` true or false, `cover_image` `http(s)://` or a path starting with `/`. 400 with the field | The cover ends up in an `img src` |
| A blog title with no `a-z` or digit (`"¿!"`), or one whose slug is taken | The empty slug is stored once, then every such post is a 500; a taken slug is a 500 | 400 for no slug; 409 for a taken one | A post needs a URL |
