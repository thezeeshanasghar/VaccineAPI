-- Online payment screenshot + daily Online match. Spec: ONLINE_PAYMENT_PROOF_SPEC.md (LOCKED v2, 2026-12-22) section 8.
-- Run on STAGING first, then PROD, BEFORE deploying the API that uses these tables.
-- phpMyAdmin: database vaccineapi, SQL tab, one step per Go. Table names MUST stay lowercase.
-- Safe for the API running today: five NEW tables, and NULLABLE columns on two tables the current
-- API does not map (EF only selects the columns it knows), so nothing breaks before the new API.
-- Before the first real picture is uploaded, db_backup.sh must leave out `paymentproofimage`
-- (spec D3); that change ships with the API, not here.


-- Step 1. Check the two tables do not have the new columns yet. Expect 0 rows.
--         If any row shows, this file already ran: STOP and tell Claude.
SELECT TABLE_NAME, COLUMN_NAME
FROM information_schema.COLUMNS
WHERE TABLE_SCHEMA = DATABASE()
  AND TABLE_NAME IN ('invoicesubmissions', 'directsales')
  AND COLUMN_NAME IN ('BankAmount', 'BankAmountByUserId', 'BankAmountAt');


-- Step 2. Backup of the two tables that get new columns (structure + rows).
CREATE TABLE invoicesubmissions_backup_proof_20261222 AS SELECT * FROM invoicesubmissions;
CREATE TABLE directsales_backup_proof_20261222 AS SELECT * FROM directsales;
SELECT (SELECT COUNT(*) FROM invoicesubmissions)                     AS invoices_live,
       (SELECT COUNT(*) FROM invoicesubmissions_backup_proof_20261222) AS invoices_backup,
       (SELECT COUNT(*) FROM directsales)                            AS sales_live,
       (SELECT COUNT(*) FROM directsales_backup_proof_20261222)      AS sales_backup;
-- live and backup counts must be equal before going on.


-- Step 3. New tables (safe to run again: IF NOT EXISTS).

-- One row per uploaded picture: who, for which payment, fingerprint. Never holds the bytes.
CREATE TABLE IF NOT EXISTS `paymentproof` (
  `Id`               VARCHAR(36)  NOT NULL,              -- random GUID, never sequential (audit: guessable ids)
  `DoctorId`         BIGINT       NOT NULL,
  `PaId`             BIGINT       NOT NULL,              -- uploader = collecting PA (from the login token)
  `ChildId`          BIGINT       NULL,                  -- NULL for a direct sale with no patient
  `Mime`             VARCHAR(20)  NOT NULL,              -- image/jpeg | image/png | image/webp
  `SizeBytes`        INT          NOT NULL,
  `Sha256`           CHAR(64)     NOT NULL,              -- kept after the picture is deleted
  `ClientVersion`    VARCHAR(30)  NULL,                  -- X-Client-Version of the uploading app
  `CreatedAt`        DATETIME(6)  NOT NULL,              -- UTC
  `DeleteAfter`      DATETIME(6)  NOT NULL,              -- CreatedAt + 7 days
  `DeletedAt`        DATETIME(6)  NULL,                  -- set when the picture row is deleted
  `NewPhotoAt`       DATETIME(6)  NULL,                  -- doctor asked for a new photo
  `NewPhotoByUserId` BIGINT       NULL,
  `NewPhotoNote`     VARCHAR(255) NULL,
  `UnlinkedAt`       DATETIME(6)  NULL,                  -- payment changed under it (spec rule 7)
  PRIMARY KEY (`Id`),
  KEY `ix_paymentproof_doctor_sha` (`DoctorId`, `Sha256`),
  KEY `ix_paymentproof_pa_created` (`PaId`, `CreatedAt`),
  KEY `ix_paymentproof_deleteafter` (`DeleteAfter`, `DeletedAt`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- The picture bytes, alone in their own table: deleting the row frees the space, and no
-- query on paymentproof can load a picture by accident. Left out of the daily backup.
CREATE TABLE IF NOT EXISTS `paymentproofimage` (
  `ProofId` VARCHAR(36) NOT NULL,
  `Bytes`   MEDIUMBLOB NOT NULL,                         -- at most 300 KB (checked by the API)
  PRIMARY KEY (`ProofId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- Which payment a picture covers: the dose rows paid together (visit), or the rows of one
-- direct sale (a bill has several rows; bill numbers are reused, so rows are linked by id).
-- Each row sets exactly one of ScheduleId / DirectSaleId.
CREATE TABLE IF NOT EXISTS `paymentprooflink` (
  `Id`           BIGINT   NOT NULL AUTO_INCREMENT,
  `ProofId`      VARCHAR(36) NOT NULL,
  `ScheduleId`   BIGINT   NULL,
  `DirectSaleId` BIGINT   NULL,
  PRIMARY KEY (`Id`),
  UNIQUE KEY `uq_paymentprooflink_proof_schedule` (`ProofId`, `ScheduleId`),
  UNIQUE KEY `uq_paymentprooflink_proof_sale` (`ProofId`, `DirectSaleId`),
  KEY `ix_paymentprooflink_schedule` (`ScheduleId`),
  KEY `ix_paymentprooflink_sale` (`DirectSaleId`),
  CONSTRAINT `ck_paymentprooflink_one` CHECK ((`ScheduleId` IS NULL) <> (`DirectSaleId` IS NULL))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- Daily Online match: one per doctor per finished day, final (no undo).
CREATE TABLE IF NOT EXISTS `onlinematch` (
  `Id`            BIGINT        NOT NULL AUTO_INCREMENT,
  `DoctorId`      BIGINT        NOT NULL,
  `Day`           DATE          NOT NULL,                -- PKT calendar day
  `RecordedTotal` DECIMAL(12,2) NOT NULL,                -- Online recorded by PAs that day
  `BankAmount`    DECIMAL(12,2) NOT NULL,                -- typed by the doctor, all accounts together
  `Difference`    DECIMAL(12,2) NOT NULL,                -- BankAmount - RecordedTotal
  `Reason`        VARCHAR(255)  NULL,                    -- required by the API when Difference <> 0
  `ByUserId`      BIGINT        NOT NULL,
  `At`            DATETIME(6)   NOT NULL,                -- UTC
  PRIMARY KEY (`Id`),
  UNIQUE KEY `uq_onlinematch_doctor_day` (`DoctorId`, `Day`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;


-- Start day per doctor (spec D6). NO ROW = feature off: nothing is flagged, counted or matched.
-- The owner adds the row on release day (see Step 7). The API ignores every payment before
-- StartDay 00:00 PKT, so no historical row is shown as missing, counted, or matched.
CREATE TABLE IF NOT EXISTS `paymentproofstart` (
  `DoctorId` BIGINT      NOT NULL,
  `StartDay` DATE        NOT NULL,
  `SetAt`    DATETIME(6) NOT NULL,
  PRIMARY KEY (`DoctorId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;


-- Step 4. Per-row "Amount you see in the bank app", stored on the confirmation itself
--         (spec D8), so payments with no screenshot keep it too. Nullable, no backfill.
ALTER TABLE invoicesubmissions
  ADD COLUMN BankAmount         DECIMAL(12,2) NULL,
  ADD COLUMN BankAmountByUserId BIGINT        NULL,
  ADD COLUMN BankAmountAt       DATETIME(6)   NULL;

ALTER TABLE directsales
  ADD COLUMN BankAmount         DECIMAL(12,2) NULL,
  ADD COLUMN BankAmountByUserId BIGINT        NULL,
  ADD COLUMN BankAmountAt       DATETIME(6)   NULL;


-- Step 5. Verify. Expect 5 tables, then 6 columns (3 per table), then all counts 0.
SELECT TABLE_NAME FROM information_schema.TABLES
WHERE TABLE_SCHEMA = DATABASE()
  AND TABLE_NAME IN ('paymentproof', 'paymentproofimage', 'paymentprooflink', 'onlinematch', 'paymentproofstart')
ORDER BY TABLE_NAME;

SELECT TABLE_NAME, COLUMN_NAME, DATA_TYPE, IS_NULLABLE
FROM information_schema.COLUMNS
WHERE TABLE_SCHEMA = DATABASE()
  AND TABLE_NAME IN ('invoicesubmissions', 'directsales')
  AND COLUMN_NAME IN ('BankAmount', 'BankAmountByUserId', 'BankAmountAt')
ORDER BY TABLE_NAME, COLUMN_NAME;

SELECT (SELECT COUNT(*) FROM paymentproof)      AS proofs,
       (SELECT COUNT(*) FROM paymentproofimage) AS images,
       (SELECT COUNT(*) FROM paymentprooflink)  AS links,
       (SELECT COUNT(*) FROM onlinematch)       AS matches,
       (SELECT COUNT(*) FROM paymentproofstart) AS starts;


-- Step 6. Only after the new API has run fine for a week: drop the two backups.
-- DROP TABLE invoicesubmissions_backup_proof_20261222;
-- DROP TABLE directsales_backup_proof_20261222;


-- Step 7. NOT NOW. Only on the day the new VacDoc is live on prod, Claude gives the date:
--         the first full day AFTER release. Example for a 28 Dec release:
-- INSERT INTO paymentproofstart (DoctorId, StartDay, SetAt) VALUES (1, '2026-12-29', UTC_TIMESTAMP(6));


-- ROLLBACK (only if told to; loses nothing that exists today, because all of this is new):
-- DROP TABLE IF EXISTS paymentprooflink;
-- DROP TABLE IF EXISTS paymentproofimage;
-- DROP TABLE IF EXISTS paymentproof;
-- DROP TABLE IF EXISTS onlinematch;
-- DROP TABLE IF EXISTS paymentproofstart;
-- ALTER TABLE invoicesubmissions DROP COLUMN BankAmount, DROP COLUMN BankAmountByUserId, DROP COLUMN BankAmountAt;
-- ALTER TABLE directsales        DROP COLUMN BankAmount, DROP COLUMN BankAmountByUserId, DROP COLUMN BankAmountAt;
