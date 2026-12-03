-- Settings saved from the admin Settings page gained a layer of JSON quoting on every save:
-- GET /admin/settings returns each value as its stored JSON text and the page sent that text
-- back as a string, which PUT stored as JSON again ("Nexora" became "\"Nexora\"", and so on).
-- The page decodes values since multirent#43; this removes the layers already stored.
--
-- Only the eleven keys that page saved are touched. Each pass peels one layer off a value whose
-- unquoted text is itself a JSON string, so a value that is already clean (a string, number,
-- object or plain text) is never touched. CASE keeps JSON_UNQUOTE away from text that is not
-- JSON. 32 passes cover 32 saves; extra passes match no rows.
--
-- Known limit: the table keeps no timestamps, so a value that really is wrapped in quotes (a
-- company name typed as "Nexora", quotes included) and saved with the fixed page before this
-- runs looks the same as one extra layer, and loses its outer quotes.
UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;

UPDATE settings SET value = JSON_UNQUOTE(value)
WHERE `key` IN ('company_name', 'company_phone', 'company_email', 'company_address', 'company_city', 'whatsapp', 'working_hours_weekday', 'working_hours_weekend', 'facebook', 'instagram', 'tiktok')
  AND CASE WHEN JSON_VALID(value) AND LEFT(value, 1) = '"'
           THEN CASE WHEN JSON_VALID(JSON_UNQUOTE(value)) THEN LEFT(JSON_UNQUOTE(value), 1) = '"' ELSE 0 END
           ELSE 0 END;
