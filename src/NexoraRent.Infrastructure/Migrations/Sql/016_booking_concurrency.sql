-- Booking concurrency (docs/adr/0013-booking-concurrency.md).
--
-- A pending booking holds its car until hold_expires_at (UTC); a job then marks it expired.
-- Pending bookings made before this migration get a fresh 24 hours rather than expiring at once.
ALTER TABLE reservations
  MODIFY status ENUM('pending', 'confirmed', 'active', 'completed', 'cancelled', 'rejected', 'expired') DEFAULT 'pending',
  ADD COLUMN hold_expires_at DATETIME NULL AFTER status,
  -- The overlap check is a range on pickup_date for one car; this index also serves the car foreign key.
  ADD KEY idx_reservations_car_pickup (tenant_id, car_id, pickup_date);

UPDATE reservations SET hold_expires_at = UTC_TIMESTAMP() + INTERVAL 24 HOUR WHERE status = 'pending';

-- Idempotency-Key of booking requests: a retried request returns the booking it made. Written in
-- the booking's transaction under the car lock; rows older than 24 hours are deleted by the job.
CREATE TABLE reservation_requests (
  tenant_id CHAR(36) NOT NULL,
  idempotency_key VARCHAR(100) NOT NULL,
  sender VARCHAR(80) NOT NULL,
  request_hash CHAR(64) NOT NULL,
  reservation_id CHAR(36) NOT NULL,
  created_at DATETIME NOT NULL,
  PRIMARY KEY (tenant_id, idempotency_key),
  KEY idx_reservation_requests_created (created_at),
  CONSTRAINT fk_reservation_requests_reservation FOREIGN KEY (tenant_id, reservation_id)
    REFERENCES reservations (tenant_id, id) ON DELETE CASCADE
-- The same charset and collation as reservations: MySQL 8 refuses a foreign key between
-- columns that differ, and its default collation (utf8mb4_0900_ai_ci) is not ours.
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
