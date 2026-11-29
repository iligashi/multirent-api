-- Extra rows for the parity run, loaded after this API's migrate and seed.
-- The Express seed has no blog posts, so add published and unpublished ones
-- with distinct dates (the blog list is ordered by published_at).

INSERT INTO blog_posts (id, title, slug, content, excerpt, cover_image, author_id, is_published, published_at)
SELECT 'eeeeeeee-0000-4000-8000-000000000001', 'Parity first post', 'parity-first-post', '<p>First</p>', 'First excerpt', NULL, id, true, '2026-01-10 09:00:00'
FROM users WHERE role = 'owner' LIMIT 1;

INSERT INTO blog_posts (id, title, slug, content, excerpt, cover_image, author_id, is_published, published_at) VALUES
  ('eeeeeeee-0000-4000-8000-000000000002', 'Parity second post', 'parity-second-post', '<p>Second</p>', NULL, 'https://img.example.test/cover.jpg', NULL, true, '2026-02-10 09:00:00'),
  ('eeeeeeee-0000-4000-8000-000000000003', 'Parity draft', 'parity-draft', '<p>Draft</p>', NULL, NULL, NULL, false, NULL);

-- One booking so availability returns blocked dates.
INSERT INTO reservations (id, reservation_no, user_id, car_id, pickup_date, dropoff_date, status, total_days, daily_rate, total_price)
SELECT 'ffffffff-0000-4000-8000-000000000001', 'DRC-PARITY-1', NULL, id, '2030-06-03 10:00:00', '2030-06-07 10:00:00', 'confirmed', 4, price_per_day, price_per_day * 4
FROM cars ORDER BY slug LIMIT 1;

-- Write parity tests (WriteParityTests.cs). The password hash is not a real hash:
-- nobody can sign in as these users; the tests sign their own access tokens.
INSERT INTO users (id, email, password_hash, first_name, last_name, phone, role) VALUES
  ('dddddddd-0000-4000-8000-000000000001', 'parity-customer@example.test', 'not-a-hash', 'Parity', 'Customer', '+38344000001', 'customer'),
  ('dddddddd-0000-4000-8000-000000000002', 'parity-other@example.test', 'not-a-hash', 'Parity', 'Other', NULL, 'customer'),
  ('dddddddd-0000-4000-8000-000000000003', 'parity-staff@example.test', 'not-a-hash', 'Parity', 'Staff', NULL, 'staff');

-- A car that cannot be booked, an inactive location and an inactive extra.
INSERT INTO cars (id, brand, model, year, slug, category, fuel, transmission, price_per_day, is_available)
VALUES ('dddddddd-0000-4000-8000-0000000000a1', 'Parity', 'Retired', 2020, 'parity-retired', 'economy', 'petrol', 'manual', 20.00, false);
INSERT INTO locations (id, name, city, is_active) VALUES ('dddddddd-0000-4000-8000-0000000000b1', 'Parity Closed Office', 'Peja', false);
INSERT INTO extras (id, name, price_per_day, is_active) VALUES ('dddddddd-0000-4000-8000-0000000000c1', 'Parity Retired Extra', 9.00, false);

-- 15% more for the second car (by slug) in July 2032, to compare seasonal prices.
INSERT INTO seasonal_pricing (id, car_id, name, start_date, end_date, multiplier)
SELECT 'dddddddd-0000-4000-8000-0000000000d1', id, 'Parity summer', '2032-07-01', '2032-07-31', 1.15
FROM cars WHERE is_available = true ORDER BY slug LIMIT 1 OFFSET 1;

-- The customer's bookings: confirmed with an extra, pending (to cancel), completed (to review).
-- And one completed booking of another customer.
INSERT INTO reservations (id, reservation_no, user_id, car_id, pickup_location, dropoff_location, pickup_date, dropoff_date, status, total_days, daily_rate, extras_total, total_price, notes)
SELECT 'dddddddd-0000-4000-8000-0000000000e1', 'DRC-PARITY-E1', 'dddddddd-0000-4000-8000-000000000001', c.id, l.id, l.id, '2033-01-10 10:00:00', '2033-01-12 10:00:00', 'confirmed', 2, c.price_per_day, 10.00, c.price_per_day * 2 + 10.00, 'Window seat'
FROM cars c, locations l WHERE c.is_available = true AND l.is_active = true ORDER BY c.slug, l.name LIMIT 1;

INSERT INTO reservations (id, reservation_no, user_id, car_id, pickup_date, dropoff_date, status, total_days, daily_rate, total_price)
SELECT 'dddddddd-0000-4000-8000-0000000000e2', 'DRC-PARITY-E2', 'dddddddd-0000-4000-8000-000000000001', id, '2033-02-10 10:00:00', '2033-02-11 10:00:00', 'pending', 1, price_per_day, price_per_day
FROM cars WHERE is_available = true ORDER BY slug LIMIT 1;

INSERT INTO reservations (id, reservation_no, user_id, car_id, pickup_date, dropoff_date, status, total_days, daily_rate, total_price)
SELECT 'dddddddd-0000-4000-8000-0000000000e3', 'DRC-PARITY-E3', 'dddddddd-0000-4000-8000-000000000001', id, '2025-03-10 10:00:00', '2025-03-12 10:00:00', 'completed', 2, price_per_day, price_per_day * 2
FROM cars WHERE is_available = true ORDER BY slug LIMIT 1;

INSERT INTO reservations (id, reservation_no, user_id, car_id, pickup_date, dropoff_date, status, total_days, daily_rate, total_price)
SELECT 'dddddddd-0000-4000-8000-0000000000e4', 'DRC-PARITY-E4', 'dddddddd-0000-4000-8000-000000000002', id, '2025-04-10 10:00:00', '2025-04-12 10:00:00', 'completed', 2, price_per_day, price_per_day * 2
FROM cars WHERE is_available = true ORDER BY slug LIMIT 1;

INSERT INTO reservation_extras (id, reservation_id, extra_id, quantity, price)
SELECT 'dddddddd-0000-4000-8000-0000000000f1', 'dddddddd-0000-4000-8000-0000000000e1', id, 1, 10.00
FROM extras WHERE is_active = true ORDER BY name LIMIT 1;

-- A loyalty account with an earn transaction (linked to a booking) and a manual one, and a
-- reward, for the /admin/loyalty parity tests.
INSERT INTO loyalty_accounts (id, user_id, points_balance, lifetime_points, tier) VALUES
  ('dddddddd-0000-4000-8000-000000000101', 'dddddddd-0000-4000-8000-000000000001', 180, 180, 'bronze');
INSERT INTO loyalty_transactions (id, account_id, reservation_id, type, points, description, created_at) VALUES
  ('dddddddd-0000-4000-8000-000000000102', 'dddddddd-0000-4000-8000-000000000101', 'dddddddd-0000-4000-8000-0000000000e3', 'earn', 150, 'Earned from reservation', '2025-03-12 12:00:00'),
  ('dddddddd-0000-4000-8000-000000000103', 'dddddddd-0000-4000-8000-000000000101', NULL, 'adjust', 30, 'Welcome bonus', '2025-03-13 12:00:00');
INSERT INTO loyalty_rewards (id, name, description, type, value, points_cost, is_active, min_tier) VALUES
  ('dddddddd-0000-4000-8000-000000000104', 'Parity free day', NULL, 'free_day', 1.00, 900, false, 'gold');

-- Notification log rows for the /admin/notifications parity tests: one linked to a booking and
-- its customer, one failed with no booking.
INSERT INTO notification_log (id, reservation_id, user_id, type, channel, recipient, status, error_message, sent_at, created_at) VALUES
  ('dddddddd-0000-4000-8000-000000000201', 'dddddddd-0000-4000-8000-0000000000e3', 'dddddddd-0000-4000-8000-000000000001', 'review_request', 'whatsapp', '+38344000001', 'sent', NULL, '2025-03-13 09:00:00', '2025-03-13 09:00:00'),
  ('dddddddd-0000-4000-8000-000000000202', NULL, NULL, 'pickup_reminder', 'whatsapp', '+38344000002', 'failed', 'Parity failure', NULL, '2025-03-14 09:00:00');

-- Expenses for the /admin/expenses parity tests, on the first available car (by slug), each on
-- its own day: two in the last year, one older.
INSERT INTO car_expenses (id, car_id, category, description, amount, expense_date, vendor, created_by)
SELECT 'dddddddd-0000-4000-8000-000000000301', id, 'repair', 'Parity brakes', 240.50, '2026-09-15', 'Parity Garage', NULL
FROM cars WHERE is_available = true ORDER BY slug LIMIT 1;
INSERT INTO car_expenses (id, car_id, category, description, amount, expense_date, vendor, created_by)
SELECT 'dddddddd-0000-4000-8000-000000000302', id, 'fuel', NULL, 61.20, '2026-10-02', NULL, NULL
FROM cars WHERE is_available = true ORDER BY slug LIMIT 1;
INSERT INTO car_expenses (id, car_id, category, description, amount, expense_date, vendor, created_by)
SELECT 'dddddddd-0000-4000-8000-000000000303', id, 'insurance', 'Parity yearly', 480.00, '2024-01-20', 'Parity Insure', NULL
FROM cars WHERE is_available = true ORDER BY slug LIMIT 1;

-- Maintenance types and records for the /admin/maintenance parity tests, on the first available
-- car (by slug). Due dates are relative to today so the alerts always have one upcoming and one
-- overdue record.
INSERT INTO maintenance_types (id, name, description, interval_km, interval_days, estimated_cost, is_active) VALUES
  ('dddddddd-0000-4000-8000-000000000401', 'Parity oil change', 'Every 90 days', 10000, 90, 80.00, true),
  ('dddddddd-0000-4000-8000-000000000402', 'Parity inspection', NULL, NULL, NULL, NULL, true);
INSERT INTO maintenance_records (id, car_id, maintenance_type_id, status, scheduled_date, next_due_date, vendor, notes)
SELECT 'dddddddd-0000-4000-8000-000000000411', id, 'dddddddd-0000-4000-8000-000000000401', 'scheduled', '2026-08-01', CURDATE() + INTERVAL 10 DAY, 'Parity Garage', 'Upcoming'
FROM cars WHERE is_available = true ORDER BY slug LIMIT 1;
INSERT INTO maintenance_records (id, car_id, maintenance_type_id, status, scheduled_date, next_due_date, vendor, notes)
SELECT 'dddddddd-0000-4000-8000-000000000412', id, 'dddddddd-0000-4000-8000-000000000402', 'scheduled', '2026-07-01', CURDATE() - INTERVAL 5 DAY, NULL, 'Overdue'
FROM cars WHERE is_available = true ORDER BY slug LIMIT 1;
INSERT INTO maintenance_records (id, car_id, maintenance_type_id, status, scheduled_date, completed_date, cost)
SELECT 'dddddddd-0000-4000-8000-000000000413', id, 'dddddddd-0000-4000-8000-000000000401', 'completed', '2026-06-01', '2026-06-02', 75.00
FROM cars WHERE is_available = true ORDER BY slug LIMIT 1;

-- Deliveries for the /admin/deliveries parity tests: the parity staff user drives reservation E3.
-- One is assigned with two positions a minute apart, one is completed.
INSERT INTO delivery_assignments (id, reservation_id, driver_id, type, status, destination_lat, destination_lng, destination_address, notes, created_at) VALUES
  ('dddddddd-0000-4000-8000-000000000501', 'dddddddd-0000-4000-8000-0000000000e3', 'dddddddd-0000-4000-8000-000000000003', 'delivery', 'assigned', 42.6629000, 21.1655000, 'Parity Street 1', 'Parity assigned', '2025-03-20 08:00:00'),
  ('dddddddd-0000-4000-8000-000000000502', 'dddddddd-0000-4000-8000-0000000000e3', 'dddddddd-0000-4000-8000-000000000003', 'return_pickup', 'completed', NULL, NULL, NULL, 'Parity completed', '2025-03-21 08:00:00');
INSERT INTO driver_locations (id, driver_id, assignment_id, lat, lng, speed, heading, recorded_at) VALUES
  ('dddddddd-0000-4000-8000-000000000511', 'dddddddd-0000-4000-8000-000000000003', 'dddddddd-0000-4000-8000-000000000501', 42.6500000, 21.1500000, 40.00, 90.00, '2025-03-20 08:10:00'),
  ('dddddddd-0000-4000-8000-000000000512', 'dddddddd-0000-4000-8000-000000000003', 'dddddddd-0000-4000-8000-000000000501', 42.6600000, 21.1600000, NULL, NULL, '2025-03-20 08:11:00');

-- A contact message for the /admin/messages parity tests, older than any real one.
INSERT INTO contact_messages (id, name, email, phone, subject, message, is_read, created_at) VALUES
  ('dddddddd-0000-4000-8000-000000000601', 'Parity Sender', 'parity-sender@example.test', NULL, 'Parity subject', 'Parity message', false, '2020-01-01 09:00:00');

-- Car images: a gallery of two on the first available car (by slug) and one on the second, so the
-- car list has cars with and without an image. The seed adds no images.
INSERT INTO car_images (id, car_id, url, alt_text, is_primary, sort_order, created_at)
SELECT 'dddddddd-0000-4000-8000-000000000701', id, 'https://img.example.test/parity-1.webp', 'Parity front', true, 0, '2026-01-01 09:00:00'
FROM cars WHERE is_available = true ORDER BY slug LIMIT 1;
INSERT INTO car_images (id, car_id, url, alt_text, is_primary, sort_order, created_at)
SELECT 'dddddddd-0000-4000-8000-000000000702', id, 'https://img.example.test/parity-2.webp', NULL, false, 1, '2026-01-01 09:01:00'
FROM cars WHERE is_available = true ORDER BY slug LIMIT 1;
INSERT INTO car_images (id, car_id, url, alt_text, is_primary, sort_order, created_at)
SELECT 'dddddddd-0000-4000-8000-000000000703', id, 'https://img.example.test/parity-3.webp', NULL, true, 0, '2026-01-01 09:02:00'
FROM cars WHERE is_available = true ORDER BY slug LIMIT 1 OFFSET 1;
