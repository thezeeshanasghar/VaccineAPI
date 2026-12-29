-- One receipt, several patients. Spec: ONE_RECEIPT_SEVERAL_PATIENTS_SPEC.md (LOCKED v1, 2026-12-29) section 7.
-- Run BEFORE the new API goes live: the new API reads both columns, so without them every screenshot page fails.
-- phpMyAdmin: database vaccineapi, SQL tab, one step per Go. Table names MUST stay lowercase.
-- Safe for the API running today: two NULLABLE columns it does not know. No row changes, no money moves.


-- Step 1. Read only. Expect two EMPTY results. If a row shows, this file already ran: STOP and tell Claude.
SHOW COLUMNS FROM paymentproof LIKE 'ReceiptAmount';
SHOW COLUMNS FROM paymentprooflink LIKE 'SeparatedAt';


-- Step 2. Read only. Do PAs send photos from the website or the phone app? Send Claude the result.
SELECT PaId, ClientVersion, COUNT(*) AS photos, MAX(CreatedAt) AS last_utc
FROM paymentproof
GROUP BY PaId, ClientVersion
ORDER BY last_utc DESC;


-- Step 3. Backup of both tables (small: the pictures are in another table). Live and backup counts must be equal.
CREATE TABLE paymentproof_backup_20261229 AS SELECT * FROM paymentproof;
CREATE TABLE paymentprooflink_backup_20261229 AS SELECT * FROM paymentprooflink;
SELECT (SELECT COUNT(*) FROM paymentproof)                     AS proofs_live,
       (SELECT COUNT(*) FROM paymentproof_backup_20261229)     AS proofs_backup,
       (SELECT COUNT(*) FROM paymentprooflink)                 AS links_live,
       (SELECT COUNT(*) FROM paymentprooflink_backup_20261229) AS links_backup;


-- Step 4. The two columns.
ALTER TABLE paymentproof     ADD COLUMN ReceiptAmount DECIMAL(12,2) NULL;   -- typed by the PA from the receipt
ALTER TABLE paymentprooflink ADD COLUMN SeparatedAt   DATETIME(6)   NULL;   -- the doctor took this patient off the transfer


-- Step 5. Check. Expect one row in each result: ReceiptAmount decimal(12,2) and SeparatedAt datetime(6), Null = YES.
SHOW COLUMNS FROM paymentproof LIKE 'ReceiptAmount';
SHOW COLUMNS FROM paymentprooflink LIKE 'SeparatedAt';


-- UNDO, only after the old API is back (the new API needs the columns):
-- ALTER TABLE paymentproof     DROP COLUMN ReceiptAmount;
-- ALTER TABLE paymentprooflink DROP COLUMN SeparatedAt;
