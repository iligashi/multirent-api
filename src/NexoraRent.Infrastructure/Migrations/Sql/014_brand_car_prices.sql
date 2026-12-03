-- Per-brand car prices (docs/adr/0011-per-brand-pricing.md). A row overrides the car's own prices
-- on one brand's storefront; with no row the brand sells the car at the car's prices.
CREATE TABLE brand_car_prices (
  tenant_id CHAR(36) NOT NULL,
  brand_id CHAR(36) NOT NULL,
  car_id CHAR(36) NOT NULL,
  price_per_day DECIMAL(10, 2) NOT NULL,
  price_per_week DECIMAL(10, 2) NULL,
  updated_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
  PRIMARY KEY (tenant_id, brand_id, car_id),
  KEY idx_brand_car_prices_car (tenant_id, car_id),
  CONSTRAINT fk_brand_car_prices_brand FOREIGN KEY (tenant_id, brand_id) REFERENCES brands (tenant_id, id) ON DELETE CASCADE,
  CONSTRAINT fk_brand_car_prices_car FOREIGN KEY (tenant_id, car_id) REFERENCES cars (tenant_id, id) ON DELETE CASCADE,
  CONSTRAINT chk_brand_car_prices_day CHECK (price_per_day > 0),
  CONSTRAINT chk_brand_car_prices_week CHECK (price_per_week IS NULL OR price_per_week > 0)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- The brand whose storefront sold a booking. NULL for staff bookings and host-less requests.
ALTER TABLE reservations
  ADD COLUMN brand_id CHAR(36) NULL AFTER tenant_id,
  ADD CONSTRAINT fk_reservations_tenant_brand FOREIGN KEY (tenant_id, brand_id) REFERENCES brands (tenant_id, id);
