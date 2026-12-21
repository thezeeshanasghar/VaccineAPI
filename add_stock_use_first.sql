-- BATCH_USE_FIRST_SPEC: doctor's "Use first" pin per lot. Check table-name case on the host
-- (SHOW TABLES LIKE 'stocks';) and run on staging, then prod.
ALTER TABLE stocks ADD COLUMN UseFirst TINYINT(1) NOT NULL DEFAULT 0;
