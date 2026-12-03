-- Locations become branches (ADR 14). The composite foreign keys from reservations follow the
-- renamed table.
RENAME TABLE locations TO branches;

-- For API instances still running the old code while a deploy rolls out: they read (and the old
-- seed writes) locations. Dropped by a later contract migration.
CREATE VIEW locations AS
  SELECT id, tenant_id, name, address, city, lat, lng, is_active FROM branches;
