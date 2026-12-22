-- Fix 2026-12-22: PaymentProof/status (and every read of a stored proof) fails with 500
-- "Unable to cast object of type 'System.Guid' to type 'System.String'".
-- MySqlConnector reads any CHAR(36) column as a Guid; the API models hold these ids as strings.
-- VARCHAR(36) is read as a string. Same values, no foreign keys, no data change.
-- Run each block in phpMyAdmin (database vaccineapi). Safe to run twice.

ALTER TABLE paymentproof MODIFY `Id` VARCHAR(36) NOT NULL;

ALTER TABLE paymentproofimage MODIFY `ProofId` VARCHAR(36) NOT NULL;

ALTER TABLE paymentprooflink MODIFY `ProofId` VARCHAR(36) NOT NULL;

-- Check (run separately; vaccine_user cannot read information_schema): each should show varchar(36).
SHOW COLUMNS FROM paymentproof LIKE 'Id';
SHOW COLUMNS FROM paymentproofimage LIKE 'ProofId';
SHOW COLUMNS FROM paymentprooflink LIKE 'ProofId';
