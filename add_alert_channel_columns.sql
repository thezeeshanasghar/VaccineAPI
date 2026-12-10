-- Alerts: per-channel sent stamps (Email / SMS / Call). WhatsApp keeps the existing
-- AlertSentAt / LastBirthdayAlertSentAt columns. Run on staging, then prod, BEFORE the API deploy
-- (the API reads these columns on every alert list).
ALTER TABLE schedules
  ADD COLUMN EmailSentAt DATETIME NULL,
  ADD COLUMN SmsSentAt DATETIME NULL,
  ADD COLUMN CallAt DATETIME NULL;

ALTER TABLE followups
  ADD COLUMN EmailSentAt DATETIME NULL,
  ADD COLUMN SmsSentAt DATETIME NULL,
  ADD COLUMN CallAt DATETIME NULL;

ALTER TABLE childs
  ADD COLUMN BirthdayEmailSentAt DATETIME NULL,
  ADD COLUMN BirthdaySmsSentAt DATETIME NULL,
  ADD COLUMN BirthdayCallAt DATETIME NULL;
