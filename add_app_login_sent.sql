-- "Send app login": last time WhatsApp was opened / the email was sent for each patient.
-- Run once on staging, then prod. Safe to run before or after the API deploy.
CREATE TABLE IF NOT EXISTS apploginsent (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  ChildId BIGINT NOT NULL,
  Channel VARCHAR(20) NOT NULL,
  SentAt DATETIME(6) NOT NULL,
  SentByUserId BIGINT NOT NULL,
  KEY ix_apploginsent_child (ChildId, Channel, SentAt)
);
