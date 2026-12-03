-- Scans and photos of drivers' documents (ADR 15). The bytes live in private storage under
-- object_key; this row exists only while the object does.
CREATE TABLE driver_document_scans (
  id CHAR(36) NOT NULL PRIMARY KEY,
  tenant_id CHAR(36) NOT NULL,
  reservation_id CHAR(36) NOT NULL,
  driver_id CHAR(36) NOT NULL,
  kind ENUM('licence_front', 'licence_back', 'id_front', 'id_back', 'passport') NOT NULL,
  object_key VARCHAR(200) NOT NULL,
  byte_size INT UNSIGNED NOT NULL,
  sha256 CHAR(64) NOT NULL,
  uploaded_by CHAR(36) NULL,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  UNIQUE KEY uq_driver_document_scans_tenant_id (tenant_id, id),
  UNIQUE KEY uq_driver_document_scans_object (object_key),
  KEY idx_driver_document_scans_driver (tenant_id, driver_id, created_at),
  CONSTRAINT fk_driver_document_scans_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id),
  CONSTRAINT fk_driver_document_scans_reservation FOREIGN KEY (tenant_id, reservation_id) REFERENCES reservations (tenant_id, id),
  -- RESTRICT, not CASCADE: a row must not vanish while its object still exists.
  CONSTRAINT fk_driver_document_scans_driver FOREIGN KEY (tenant_id, driver_id) REFERENCES rental_drivers (tenant_id, id),
  CONSTRAINT fk_driver_document_scans_uploaded_by FOREIGN KEY (uploaded_by) REFERENCES users (id) ON DELETE SET NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
