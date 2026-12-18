using System;
using VaccineAPI.Controllers;
using VaccineAPI.Models;

namespace VaccineAPI.Services
{
    // Minimum-age floor for planned dose dates (SCHEDULE_MINAGE_FLOOR_SPEC.md, mock approved 2026-12-18).
    // When the gap rule moves a later dose, it lands on the later of (previous dose + MinGap) and
    // (DOB + Dose.MinAge). Dates that already meet the gap are never moved. At registration a template
    // date is lifted to DOB + MinAge. Flag `schedule.minage_floor` OFF (default, or missing row) = log
    // only, old dates written; ON = floored dates written. Every decision is logged either way.
    public static class MinAgeFloor
    {
        public const string Flag = "schedule.minage_floor";

        public const string PathGive = "give";
        public const string PathBulkGive = "bulkgive";
        public const string PathReschedule = "reschedule";
        public const string PathRegister = "register";

        // Same test as ScheduleController.CalculateAddedDoseDate: custom / travel / special / adult
        // children are dated from today on purpose and are never floored.
        public static bool IsAgeBased(string? childType) =>
            string.IsNullOrEmpty(childType) || string.Equals(childType, "regular", StringComparison.OrdinalIgnoreCase);

        // Gap rule is moving or checking a later, not-given dose. `current` is its planned date, `gapFloor`
        // is previous dose + MinGap. Returns the date to keep on the row.
        public static DateTime ForMovedDose(Context db, string path, long childId, string? childType, DateTime dob,
            Dose dose, long scheduleId, DateTime current, DateTime gapFloor)
        {
            current = current.Date;
            gapFloor = gapFloor.Date;
            var moving = current < gapFloor;
            var result = moving ? gapFloor : current;
            if (!IsAgeBased(childType) || dose.MinAge <= 0) return result;

            var ageDate = ScheduleController.calculateDate(dob.Date, dose.MinAge).Date;
            if (moving)
            {
                if (ageDate <= gapFloor) return result;
                var on = FeatureFlags.IsOn(db, Flag);
                var written = on ? ageDate : gapFloor;
                Log(db, path, "floor", childId, dose.Id, scheduleId, current, gapFloor, ageDate, written, on);
                return written;
            }

            // Not moved by the gap rule but still below the minimum age: hand-moved or old planned row.
            // Left alone by design; counted so the owner can see how many exist.
            if (ageDate > current)
                Log(db, path, "between", childId, dose.Id, scheduleId, current, gapFloor, ageDate, current, FeatureFlags.IsOn(db, Flag));
            return result;
        }

        // Registration: `templateDate` is DOB + DoctorSchedule.GapInDays. The MinGap floor that follows
        // in ChildController still applies to whatever this returns.
        public static DateTime ForRegistration(Context db, long childId, string? childType, DateTime dob, Dose dose,
            DateTime templateDate)
        {
            if (!IsAgeBased(childType) || dose.MinAge <= 0) return templateDate;
            var ageDate = ScheduleController.calculateDate(dob.Date, dose.MinAge).Date;
            if (ageDate <= templateDate.Date) return templateDate;
            var on = FeatureFlags.IsOn(db, Flag);
            var written = on ? ageDate : templateDate;
            Log(db, PathRegister, "floor", childId, dose.Id, 0, templateDate.Date, templateDate.Date, ageDate, written.Date, on);
            return written;
        }

        private static void Log(Context db, string path, string kind, long childId, long doseId, long scheduleId,
            DateTime oldDate, DateTime gapDate, DateTime ageDate, DateTime written, bool flagOn)
        {
            try
            {
                Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlRaw(db.Database,
                    "INSERT INTO schedule_minage_floor_log (Path, Kind, ChildId, DoseId, ScheduleId, OldDate, GapDate, AgeDate, WrittenDate, FlagOn, CreatedAt) "
                    + "VALUES ({0}, {1}, {2}, {3}, {4}, {5}, {6}, {7}, {8}, {9}, {10})",
                    path, kind, childId, doseId, scheduleId, oldDate.Date, gapDate.Date, ageDate.Date, written.Date, flagOn, Pkt.NowWall());
            }
            catch (Exception e)
            {
                // Table missing or DB hiccup: the log must never be the reason a request fails.
                Console.WriteLine("schedule_minage_floor_log insert failed: " + e.Message);
            }
        }
    }
}
