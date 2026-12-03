-- The drivers of a rental, their licence and identity documents and the pick-up check
-- (docs/adr/0012-rental-drivers-and-documents.md). Personal fields are nullable because the
-- retention job clears them a year after the rental closes; purged_at records when. One primary
-- driver per rental is enforced by the API under a lock on the reservation row (MariaDB refuses a
-- generated-column unique key on a column with a cascading foreign key).
CREATE TABLE rental_drivers (
  id CHAR(36) NOT NULL PRIMARY KEY,
  tenant_id CHAR(36) NOT NULL,
  reservation_id CHAR(36) NOT NULL,
  is_primary BOOLEAN NOT NULL DEFAULT FALSE,
  full_name VARCHAR(200) NULL,
  date_of_birth DATE NULL,
  licence_number VARCHAR(50) NULL,
  licence_country CHAR(2) NULL,
  licence_categories VARCHAR(50) NULL,
  licence_issued_on DATE NULL,
  licence_expires_on DATE NULL,
  id_document_type ENUM('kosovo_id', 'passport') NULL,
  id_document_number VARCHAR(50) NULL,
  id_document_expires_on DATE NULL,
  check_result ENUM('passed', 'failed') NOT NULL,
  check_failures JSON NOT NULL,
  checked_by CHAR(36) NULL,
  checked_at DATETIME NOT NULL,
  retention_hold BOOLEAN NOT NULL DEFAULT FALSE,
  purged_at DATETIME NULL,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  updated_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
  UNIQUE KEY uq_rental_drivers_tenant_id (tenant_id, id),
  KEY idx_rental_drivers_reservation (tenant_id, reservation_id),
  CONSTRAINT fk_rental_drivers_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id),
  CONSTRAINT fk_rental_drivers_reservation FOREIGN KEY (tenant_id, reservation_id) REFERENCES reservations (tenant_id, id) ON DELETE CASCADE,
  CONSTRAINT fk_rental_drivers_checked_by FOREIGN KEY (checked_by) REFERENCES users (id) ON DELETE SET NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
