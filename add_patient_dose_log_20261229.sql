-- Patient and dose log (PATIENT_DOSE_LOG_SPEC.md): creates what is missing and turns the log on.
-- Safe to run more than once. Existing rows are kept. Run in phpMyAdmin, database vaccineapi, SQL tab.

CREATE TABLE IF NOT EXISTS featureflags (
  FlagKey     VARCHAR(80)  NOT NULL,
  IsOn        TINYINT(1)   NOT NULL DEFAULT 0,
  UpdatedAt   DATETIME     NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
  Note        VARCHAR(255) NULL,
  PRIMARY KEY (FlagKey)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS financialaudit (
  Id            BIGINT       NOT NULL AUTO_INCREMENT,
  At            DATETIME(3)  NOT NULL DEFAULT CURRENT_TIMESTAMP(3),
  Action        VARCHAR(40)  NOT NULL,
  DoctorId      BIGINT       NULL,
  ClinicId      BIGINT       NULL,
  ChildId       BIGINT       NULL,
  ScheduleId    BIGINT       NULL,
  InvoiceSubmissionId BIGINT NULL,
  InvoiceNumber VARCHAR(40)  NULL,
  AssignmentId  BIGINT       NULL,
  Amount        DECIMAL(12,2) NULL,
  ActorUserId   BIGINT       NULL,
  ActorRole     VARCHAR(20)  NULL,
  ActorSource   VARCHAR(10)  NOT NULL,
  ClaimedPaId   BIGINT       NULL,
  Endpoint      VARCHAR(120) NULL,
  ClientVersion VARCHAR(30)  NULL,
  Detail        JSON         NULL,
  PRIMARY KEY (Id),
  KEY ix_fa_child (ChildId, At),
  KEY ix_fa_invoice (InvoiceSubmissionId),
  KEY ix_fa_actor (ActorUserId, At),
  KEY ix_fa_doctor_at (DoctorId, At)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- Turn the log on (the server notices within a minute).
INSERT INTO featureflags (FlagKey, IsOn, Note)
VALUES ('identity.stamp', 1, 'Patient and dose log: writes financialaudit')
ON DUPLICATE KEY UPDATE IsOn = 1;

-- Nobody can change or delete a log row afterwards.
DROP TRIGGER IF EXISTS financialaudit_no_update;
CREATE TRIGGER financialaudit_no_update BEFORE UPDATE ON financialaudit FOR EACH ROW
  SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'financialaudit is append-only: UPDATE is not allowed';
DROP TRIGGER IF EXISTS financialaudit_no_delete;
CREATE TRIGGER financialaudit_no_delete BEFORE DELETE ON financialaudit FOR EACH ROW
  SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'financialaudit is append-only: DELETE is not allowed';

-- Check: IsOn = 1 and Triggers = 2.
SELECT f.FlagKey, f.IsOn, (SELECT COUNT(*) FROM financialaudit) AS LogRows,
       (SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE EVENT_OBJECT_TABLE = 'financialaudit' AND TRIGGER_SCHEMA = DATABASE()) AS Triggers
FROM featureflags f WHERE f.FlagKey = 'identity.stamp';

-- To turn the log off:   UPDATE featureflags SET IsOn = 0 WHERE FlagKey = 'identity.stamp';
