-- SaaS phase 1, customer accounts, step 3 of 3 (contract): customers live only in
-- customer_accounts and staff roles only in memberships. See
-- docs/adr/0004-staff-identity-and-customer-accounts.md, step 3.2.
--
-- The running release (step 3.1) reads none of these columns. MigrationRunner refuses this file
-- while a customer, a customer row or a staff user has not been carried over: that is done by the
-- previous release's `migrate`, which this one no longer has the code for.

-- The foreign keys from user_id to users were created without names (001, 002), so MySQL
-- generated them (reservations_ibfk_1, ...). Each is looked up by its column.
SET @sql = 'DO 0';
SELECT CONCAT('ALTER TABLE reservations DROP FOREIGN KEY `', constraint_name, '`') INTO @sql
FROM information_schema.key_column_usage
WHERE table_schema = DATABASE() AND table_name = 'reservations' AND column_name = 'user_id' AND referenced_table_name = 'users'
LIMIT 1;
PREPARE statement FROM @sql;
EXECUTE statement;
DEALLOCATE PREPARE statement;

SET @sql = 'DO 0';
SELECT CONCAT('ALTER TABLE reviews DROP FOREIGN KEY `', constraint_name, '`') INTO @sql
FROM information_schema.key_column_usage
WHERE table_schema = DATABASE() AND table_name = 'reviews' AND column_name = 'user_id' AND referenced_table_name = 'users'
LIMIT 1;
PREPARE statement FROM @sql;
EXECUTE statement;
DEALLOCATE PREPARE statement;

SET @sql = 'DO 0';
SELECT CONCAT('ALTER TABLE loyalty_accounts DROP FOREIGN KEY `', constraint_name, '`') INTO @sql
FROM information_schema.key_column_usage
WHERE table_schema = DATABASE() AND table_name = 'loyalty_accounts' AND column_name = 'user_id' AND referenced_table_name = 'users'
LIMIT 1;
PREPARE statement FROM @sql;
EXECUTE statement;
DEALLOCATE PREPARE statement;

SET @sql = 'DO 0';
SELECT CONCAT('ALTER TABLE notification_log DROP FOREIGN KEY `', constraint_name, '`') INTO @sql
FROM information_schema.key_column_usage
WHERE table_schema = DATABASE() AND table_name = 'notification_log' AND column_name = 'user_id' AND referenced_table_name = 'users'
LIMIT 1;
PREPARE statement FROM @sql;
EXECUTE statement;
DEALLOCATE PREPARE statement;

-- The indexes on user_id go first and by name: dropping the column alone would shrink the
-- composite uq_loyalty_accounts_tenant_user to a unique key on tenant_id.
ALTER TABLE reservations DROP INDEX idx_res_user, DROP COLUMN user_id;
ALTER TABLE reviews DROP COLUMN user_id;
ALTER TABLE loyalty_accounts
  DROP INDEX uq_loyalty_accounts_tenant_user,
  DROP INDEX idx_loyalty_accounts_user,
  DROP COLUMN user_id;
ALTER TABLE notification_log DROP COLUMN user_id;

-- A review and a loyalty account always belong to a customer (a reservation may be a guest's,
-- a notification nobody's). Changing a foreign-key column needs the checks off (see 008).
SET FOREIGN_KEY_CHECKS = 0;
ALTER TABLE reviews MODIFY customer_account_id CHAR(36) NOT NULL;
ALTER TABLE loyalty_accounts MODIFY customer_account_id CHAR(36) NOT NULL;
SET FOREIGN_KEY_CHECKS = 1;

-- Roles are memberships' (ADR 6). Customers' old rows in users stay: without a membership they
-- cannot sign in as staff, and nothing else reads them.
ALTER TABLE users DROP COLUMN role;

-- Sessions from before the cutover (revoked by 010) have no subject type; every newer one has.
DELETE FROM refresh_token_sessions WHERE subject_type IS NULL;
ALTER TABLE refresh_token_sessions MODIFY subject_type ENUM('staff', 'customer') NOT NULL;
