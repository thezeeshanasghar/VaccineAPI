-- Doctor account deletion requests. Spec: DOCTOR_SIGNUP_DELETE_SPEC.md section 7.
-- phpMyAdmin: database vaccineapi, SQL tab, one Go. Table name MUST stay lowercase.
-- One NEW table, nothing else changes: safe for the API running today. Run BEFORE deploying the new API.
CREATE TABLE IF NOT EXISTS `doctordeletionrequests` (
  `Id`             BIGINT      NOT NULL AUTO_INCREMENT,
  `DoctorId`       BIGINT      NOT NULL,
  `Status`         VARCHAR(20) NOT NULL,          -- Pending | Cancelled | Done
  `RequestedAt`    DATETIME(6) NOT NULL,          -- UTC
  `DueAt`          DATETIME(6) NOT NULL,          -- UTC
  `ClosedAt`       DATETIME(6) NULL,              -- UTC
  `ClosedByUserId` BIGINT      NULL,
  PRIMARY KEY (`Id`),
  KEY `IX_doctordeletionrequests_Status_RequestedAt` (`Status`, `RequestedAt`),
  KEY `IX_doctordeletionrequests_DoctorId` (`DoctorId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
