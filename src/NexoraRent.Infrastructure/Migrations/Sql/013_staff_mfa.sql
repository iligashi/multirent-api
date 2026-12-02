-- Two-factor sign-in for staff (docs/adr/0010-staff-mfa.md). The TOTP secret is encrypted by the
-- API (AES-GCM, MFA_ENCRYPTION_KEY); the database never sees it in the clear. enabled_at is NULL
-- while a set-up waits for its first code. last_used_step refuses a code used before.
CREATE TABLE staff_mfa (
  user_id CHAR(36) NOT NULL PRIMARY KEY,
  secret_sealed VARCHAR(255) NOT NULL,
  enabled_at DATETIME NULL,
  last_used_step BIGINT NULL,
  updated_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
  CONSTRAINT fk_staff_mfa_user FOREIGN KEY (user_id) REFERENCES users (id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- Single-use recovery codes, only their SHA-256 hashes.
CREATE TABLE staff_mfa_recovery_codes (
  id BIGINT AUTO_INCREMENT PRIMARY KEY,
  user_id CHAR(36) NOT NULL,
  code_hash CHAR(64) NOT NULL,
  used_at DATETIME NULL,
  UNIQUE KEY uq_mfa_recovery_user_code (user_id, code_hash),
  CONSTRAINT fk_mfa_recovery_user FOREIGN KEY (user_id) REFERENCES users (id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- The second sign-in step: a password was right, a code is still due. The token is stored hashed,
-- lives 5 minutes, allows a few attempts and one success.
CREATE TABLE staff_mfa_challenges (
  id CHAR(36) NOT NULL PRIMARY KEY,
  user_id CHAR(36) NOT NULL,
  token_hash CHAR(64) NOT NULL UNIQUE,
  expires_at DATETIME NOT NULL,
  attempts INT NOT NULL DEFAULT 0,
  used_at DATETIME NULL,
  INDEX idx_mfa_challenges_expiry (expires_at),
  CONSTRAINT fk_mfa_challenges_user FOREIGN KEY (user_id) REFERENCES users (id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
