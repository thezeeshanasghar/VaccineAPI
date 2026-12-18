-- Schedule minimum-age floor (SCHEDULE_MINAGE_FLOOR_SPEC.md), Phase 1a.
-- Run on staging, then prod (phpMyAdmin). Optional before deploy: the API never fails without it,
-- it only cannot record the log. The flag is seeded OFF = log only, old dates still written.
--
-- Read the log:
--   SELECT Path, Kind, COUNT(*), COUNT(DISTINCT ChildId) FROM schedule_minage_floor_log GROUP BY Path, Kind;
--   SELECT l.*, d.Name FROM schedule_minage_floor_log l JOIN doses d ON d.Id = l.DoseId ORDER BY l.Id DESC LIMIT 200;
-- Phase 1b, turn the floor ON (writes the floored dates):
--   UPDATE featureflags SET IsOn = 1 WHERE FlagKey = 'schedule.minage_floor';
-- Turn it OFF again:
--   UPDATE featureflags SET IsOn = 0 WHERE FlagKey = 'schedule.minage_floor';

CREATE TABLE IF NOT EXISTS schedule_minage_floor_log (
  Id          BIGINT      NOT NULL AUTO_INCREMENT,
  Path        VARCHAR(20) NOT NULL,   -- give / bulkgive / reschedule / register
  Kind        VARCHAR(10) NOT NULL,   -- floor = age floor changed (or would change) the date, between = left alone below min age
  ChildId     BIGINT      NOT NULL,
  DoseId      BIGINT      NOT NULL,
  ScheduleId  BIGINT      NOT NULL,   -- 0 at registration (row not saved yet)
  OldDate     DATETIME    NOT NULL,   -- planned date before the move
  GapDate     DATETIME    NOT NULL,   -- previous dose + MinGap (registration: template date)
  AgeDate     DATETIME    NOT NULL,   -- DOB + Dose.MinAge
  WrittenDate DATETIME    NOT NULL,   -- what was actually saved
  FlagOn      TINYINT(1)  NOT NULL,
  CreatedAt   DATETIME    NOT NULL,   -- PKT
  PRIMARY KEY (Id),
  KEY ix_sminfloor_created (CreatedAt),
  KEY ix_sminfloor_child (ChildId)
);

INSERT IGNORE INTO featureflags (FlagKey, IsOn, Note) VALUES
  ('schedule.minage_floor', 0, 'Schedule min-age floor: OFF = log only, ON = write floored dates');
