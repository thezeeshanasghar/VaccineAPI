-- Patient and dose log: everything that happened to one patient. Read only.
-- Put the MR number on the last WHERE line. Works for deleted patients too. Times are Pakistan time.
SELECT f.At + INTERVAL 5 HOUR AS action_time, f.Action,
       d.Name AS dose, f.Detail AS old_and_new,
       f.ActorRole AS login_type, doc.DisplayName AS doctor, pa.Name AS pa, m.Name AS manager,
       f.ActorSource, f.Endpoint
FROM financialaudit f
LEFT JOIN schedules s ON s.Id = f.ScheduleId
LEFT JOIN doses d ON d.Id = COALESCE(s.DoseId, JSON_EXTRACT(f.Detail, '$.DoseId'))
LEFT JOIN doctors doc ON doc.UserId = f.ActorUserId AND f.ActorRole = 'DOCTOR'
LEFT JOIN personalassistant pa ON pa.UserId = f.ActorUserId AND f.ActorRole = 'PA'
LEFT JOIN manager m ON m.UserId = f.ActorUserId AND f.ActorRole = 'MANAGER'
WHERE f.ChildId = 8972
ORDER BY f.Id;
