-- SaaS phase 1, step 3 of 4 (enforce): every tenant-owned row has a tenant, a row can only point
-- at rows of its own tenant, and business keys are unique per tenant. See
-- docs/adr/0007-tenant-aware-keys.md.
--
-- MigrationRunner runs TenancyBackfill before this file and refuses to start it while any row
-- still has no tenant, so the NOT NULL changes cannot fail half way. They come first and are
-- safe to repeat; the key changes after them are not.
--
-- The single-column foreign keys stay until step 4 (contract), which drops them with users.role.
-- The composite keys added here repeat their ON DELETE action, so a delete behaves as before.
-- Rebuilding keys copies each table: run `migrate` in a quiet moment.

-- 1. tenant_id NOT NULL on every tenant-owned table. A table that must be copied for this (cars,
-- with its FULLTEXT index) refuses to change a foreign-key column while foreign key checks are on.
-- Only the NULL-ability changes here, and the runner has checked there are no NULLs, so the checks
-- are off for this section only; the keys of sections 2-4 are added, and validated, with them on.
SET FOREIGN_KEY_CHECKS = 0;
ALTER TABLE locations MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE cars MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE car_images MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE extras MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE reservations MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE reservation_extras MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE seasonal_pricing MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE pricing_rules MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE reviews MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE blog_posts MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE contact_messages MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE settings MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE car_expenses MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE maintenance_types MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE maintenance_records MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE loyalty_accounts MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE loyalty_transactions MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE loyalty_rewards MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE notification_templates MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE notification_log MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE delivery_assignments MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE driver_locations MODIFY tenant_id CHAR(36) NOT NULL;
ALTER TABLE admin_audit_log MODIFY tenant_id CHAR(36) NOT NULL;
SET FOREIGN_KEY_CHECKS = 1;

-- 2. Business keys unique per tenant instead of globally. The unnamed UNIQUE columns of
-- 001/002 got their column's name as index name.
ALTER TABLE cars
  ADD UNIQUE KEY uq_cars_tenant_slug (tenant_id, slug),
  ADD UNIQUE KEY uq_cars_tenant_license_plate (tenant_id, license_plate),
  ADD UNIQUE KEY uq_cars_tenant_vin (tenant_id, vin),
  DROP INDEX slug,
  DROP INDEX license_plate,
  DROP INDEX vin,
  DROP INDEX idx_cars_slug;
ALTER TABLE reservations
  ADD UNIQUE KEY uq_reservations_tenant_number (tenant_id, reservation_no),
  DROP INDEX reservation_no;
ALTER TABLE blog_posts
  ADD UNIQUE KEY uq_blog_posts_tenant_slug (tenant_id, slug),
  DROP INDEX slug;
ALTER TABLE notification_templates
  ADD UNIQUE KEY uq_notification_templates_tenant_type_channel (tenant_id, type, channel),
  DROP INDEX uq_template_type_channel;
-- loyalty_accounts.user_id keeps an index of its own for its foreign key to users.
ALTER TABLE loyalty_accounts
  ADD UNIQUE KEY uq_loyalty_accounts_tenant_user (tenant_id, user_id),
  ADD INDEX idx_loyalty_accounts_user (user_id);
ALTER TABLE loyalty_accounts DROP INDEX user_id;
-- One value per key and tenant; the primary key leads with tenant_id, so it also serves the
-- foreign key to tenants.
ALTER TABLE settings DROP PRIMARY KEY, ADD PRIMARY KEY (tenant_id, `key`);
ALTER TABLE settings DROP INDEX idx_settings_tenant;

-- 3. The booking overlap check (tenant_id = ? AND car_id = ? AND status IN (...) AND dates)
-- leads with the tenant; the index also serves the composite foreign key to cars below.
ALTER TABLE reservations
  ADD INDEX idx_res_tenant_car_status_dates (tenant_id, car_id, status, pickup_date, dropoff_date),
  DROP INDEX idx_res_car_status_dates;

-- 4. Composite foreign keys: a row can only reference a row of its own tenant. References that
-- are SET NULL on delete (loyalty_transactions.reservation_id, notification_log.reservation_id)
-- cannot be composite, because SET NULL would also clear the NOT NULL tenant_id; the code checks
-- those. References to users stay single-column: users are global until ADR 4's split.
ALTER TABLE car_images
  ADD CONSTRAINT fk_car_images_tenant_car FOREIGN KEY (tenant_id, car_id) REFERENCES cars (tenant_id, id) ON DELETE CASCADE;
ALTER TABLE reservations
  ADD CONSTRAINT fk_reservations_tenant_car FOREIGN KEY (tenant_id, car_id) REFERENCES cars (tenant_id, id),
  ADD CONSTRAINT fk_reservations_tenant_pickup FOREIGN KEY (tenant_id, pickup_location) REFERENCES locations (tenant_id, id),
  ADD CONSTRAINT fk_reservations_tenant_dropoff FOREIGN KEY (tenant_id, dropoff_location) REFERENCES locations (tenant_id, id);
ALTER TABLE reservation_extras
  ADD CONSTRAINT fk_reservation_extras_tenant_reservation FOREIGN KEY (tenant_id, reservation_id) REFERENCES reservations (tenant_id, id) ON DELETE CASCADE,
  ADD CONSTRAINT fk_reservation_extras_tenant_extra FOREIGN KEY (tenant_id, extra_id) REFERENCES extras (tenant_id, id);
ALTER TABLE seasonal_pricing
  ADD CONSTRAINT fk_seasonal_pricing_tenant_car FOREIGN KEY (tenant_id, car_id) REFERENCES cars (tenant_id, id) ON DELETE CASCADE;
ALTER TABLE pricing_rules
  ADD CONSTRAINT fk_pricing_rules_tenant_car FOREIGN KEY (tenant_id, car_id) REFERENCES cars (tenant_id, id) ON DELETE CASCADE;
ALTER TABLE reviews
  ADD CONSTRAINT fk_reviews_tenant_reservation FOREIGN KEY (tenant_id, reservation_id) REFERENCES reservations (tenant_id, id);
ALTER TABLE car_expenses
  ADD CONSTRAINT fk_car_expenses_tenant_car FOREIGN KEY (tenant_id, car_id) REFERENCES cars (tenant_id, id) ON DELETE CASCADE;
ALTER TABLE maintenance_records
  ADD CONSTRAINT fk_maintenance_records_tenant_car FOREIGN KEY (tenant_id, car_id) REFERENCES cars (tenant_id, id) ON DELETE CASCADE,
  ADD CONSTRAINT fk_maintenance_records_tenant_type FOREIGN KEY (tenant_id, maintenance_type_id) REFERENCES maintenance_types (tenant_id, id);
ALTER TABLE loyalty_transactions
  ADD CONSTRAINT fk_loyalty_transactions_tenant_account FOREIGN KEY (tenant_id, account_id) REFERENCES loyalty_accounts (tenant_id, id) ON DELETE CASCADE;
ALTER TABLE delivery_assignments
  ADD CONSTRAINT fk_delivery_assignments_tenant_reservation FOREIGN KEY (tenant_id, reservation_id) REFERENCES reservations (tenant_id, id) ON DELETE CASCADE;
ALTER TABLE driver_locations
  ADD CONSTRAINT fk_driver_locations_tenant_assignment FOREIGN KEY (tenant_id, assignment_id) REFERENCES delivery_assignments (tenant_id, id) ON DELETE CASCADE;
