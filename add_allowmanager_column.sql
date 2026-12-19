-- AllowManager: VacAdmin tick that shows the Managers menu in VacDoc.
-- OFF by default; turned ON only for doctors who already have at least one manager,
-- so nobody who uses managers today loses the menu.
ALTER TABLE doctors ADD COLUMN AllowManager TINYINT(1) NOT NULL DEFAULT 0;
UPDATE doctors d SET d.AllowManager = 1 WHERE EXISTS (SELECT 1 FROM manager m WHERE m.DoctorId = d.Id);
