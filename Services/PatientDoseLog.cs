using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using VaccineAPI.Models;

namespace VaccineAPI.Services
{
    // Registrations, patient edits and dose changes, with old and new values, for looking up in SQL.
    // Rows go into financialaudit while the identity.stamp flag is on. See PATIENT_DOSE_LOG_SPEC.md.
    //
    // Called from Context.SaveChanges, so every route is covered without per-controller code:
    // Collect reads old and new values before the save, Write inserts the rows after it succeeded
    // (new ids exist only then). Write is plain SQL on the same connection and transaction, so it
    // rolls back with the action, and a failed insert leaves nothing behind in the change tracker.
    public static class PatientDoseLog
    {
        public sealed class Pending
        {
            internal readonly List<(string Action, Child? Child, Schedule? Dose, Dictionary<string, object?> Detail)> Rows = new();
            internal readonly List<long> PhoneChangedUserIds = new();
        }

        private static readonly string[] ChildFields =
            { nameof(Child.Name), nameof(Child.FatherName), nameof(Child.DOB), nameof(Child.Gender), nameof(Child.Type), nameof(Child.ClinicId), nameof(Child.IsInactive) };
        // Recorded as "changed" only: the log never holds the value.
        private static readonly string[] PrivateChildFields = { nameof(Child.CNIC), nameof(Child.Email) };
        private static readonly string[] DoseFields =
            { nameof(Schedule.IsDone), nameof(Schedule.GivenDate), nameof(Schedule.Date), nameof(Schedule.BrandId), nameof(Schedule.IsSkip),
              nameof(Schedule.IsDisease), nameof(Schedule.DiseaseYear), nameof(Schedule.Amount), nameof(Schedule.Lot) };

        // registered: children added through this same Context (one request). Their schedule being built
        // is part of the registration, so only doses already given are logged for them.
        public static Pending? Collect(Context db, HashSet<long> registered)
        {
            try
            {
                var entries = db.ChangeTracker.Entries()
                    .Where(e => (e.State == EntityState.Added || e.State == EntityState.Modified || e.State == EntityState.Deleted)
                                && (e.Entity is Child || e.Entity is Schedule || e.Entity is User))
                    .ToList();
                if (entries.Count == 0) return null;

                var p = new Pending();
                var newChildren = entries.Where(e => e.State == EntityState.Added).Select(e => e.Entity).OfType<Child>().ToHashSet();
                var goneChildren = entries.Where(e => e.State == EntityState.Deleted).Select(e => e.Entity).OfType<Child>().Select(c => c.Id).ToHashSet();

                foreach (var e in entries)
                {
                    if (e.Entity is Child child) CollectChild(p, e, child);
                    else if (e.Entity is Schedule dose)
                        CollectDose(p, e, dose,
                            givenOnly: registered.Contains(dose.ChildId) || goneChildren.Contains(dose.ChildId)
                                       || (dose.Child != null && newChildren.Contains(dose.Child)));
                    else if (e.Entity is User user && e.State == EntityState.Modified && user.UserType == "PARENT"
                             && (Changed(e, nameof(User.MobileNumber)) || Changed(e, nameof(User.CountryCode))))
                        p.PhoneChangedUserIds.Add(user.Id);
                }

                if (p.Rows.Count == 0 && p.PhoneChangedUserIds.Count == 0) return null;
                return FeatureFlags.IsOn(db, FinancialAudit.Flag) ? p : null;
            }
            catch (Exception ex) { NotWritten(ex); return null; }
        }

        private static void CollectChild(Pending p, EntityEntry e, Child child)
        {
            if (e.State == EntityState.Added)
                p.Rows.Add(("PatientRegister", child, null, new Dictionary<string, object?>
                {
                    ["Name"] = child.Name, ["DOB"] = Show(child.DOB), ["Type"] = child.Type, ["ClinicId"] = child.ClinicId,
                    ["AddedByPaId"] = child.AddedByPaId, ["AddedByAgentId"] = child.AddedByAgentId
                }));
            else if (e.State == EntityState.Deleted)
                p.Rows.Add(("PatientDelete", child, null, new Dictionary<string, object?>
                {
                    ["Name"] = child.Name, ["DOB"] = Show(child.DOB), ["ClinicId"] = child.ClinicId, ["RegisteredAt"] = child.CreatedAt == null ? null : Show(Pkt.ToPkt(child.CreatedAt.Value))   // Pakistan time
                }));
            else
            {
                var detail = Changes(e, ChildFields);
                foreach (var f in PrivateChildFields)
                    if (Changed(e, f)) detail[f] = "changed";
                // Moved to another parent account: that is how a number change is saved for one of several siblings.
                if (Changed(e, nameof(Child.UserId))) detail["Phone"] = "changed";
                if (detail.Count > 0) p.Rows.Add(("PatientEdit", child, null, detail));
            }
        }

        private static void CollectDose(Pending p, EntityEntry e, Schedule dose, bool givenOnly)
        {
            // Every row says which dose it was: the schedule row may be gone when someone looks this up.
            bool wasGiven = e.State != EntityState.Added && Equals(e.OriginalValues[nameof(Schedule.IsDone)], true);
            bool isGiven = e.State != EntityState.Deleted && dose.IsDone;
            if (givenOnly && !wasGiven && !isGiven) return;

            if (e.State == EntityState.Modified)
            {
                var detail = Changes(e, DoseFields);
                if (detail.Count == 0) return;
                detail["DoseId"] = dose.DoseId;
                p.Rows.Add(("DoseChange", null, dose, detail));
                return;
            }
            var values = e.State == EntityState.Deleted ? e.OriginalValues : e.CurrentValues;
            p.Rows.Add((e.State == EntityState.Deleted ? "DoseDelete" : "DoseAdd", null, dose, new Dictionary<string, object?>
            {
                ["DoseId"] = values[nameof(Schedule.DoseId)],
                ["Date"] = Show(values[nameof(Schedule.Date)]),
                ["IsDone"] = values[nameof(Schedule.IsDone)],
                ["GivenDate"] = Show(values[nameof(Schedule.GivenDate)]),
                ["BrandId"] = values[nameof(Schedule.BrandId)]
            }));
        }

        // Call after the save. Null = nothing to write.
        public static void Write(Context db, Pending? p, HashSet<long> registered)
        {
            if (p == null) return;
            try
            {
                foreach (var (sql, args) in Inserts(db, p, registered)) db.Database.ExecuteSqlRaw(sql, args!);
            }
            catch (Exception ex) when (!TransactionIsDead(db, ex)) { NotWritten(ex); }
        }

        public static async Task WriteAsync(Context db, Pending? p, HashSet<long> registered, CancellationToken ct)
        {
            if (p == null) return;
            try
            {
                foreach (var (sql, args) in Inserts(db, p, registered)) await db.Database.ExecuteSqlRawAsync(sql, args!, ct);
            }
            catch (Exception ex) when (!TransactionIsDead(db, ex)) { NotWritten(ex); }
        }

        private static List<(string Sql, object?[] Args)> Inserts(Context db, Pending p, HashSet<long> registered)
        {
            var rows = new List<FinancialAuditRow>();
            foreach (var r in p.Rows)
            {
                if (r.Action == "PatientRegister") registered.Add(r.Child!.Id);
                rows.Add(FinancialAudit.Row(r.Action, clinicId: r.Child?.ClinicId, childId: r.Child?.Id ?? r.Dose!.ChildId,
                    scheduleId: r.Dose?.Id, detail: r.Detail));
            }
            // The number belongs to the parent account, so every child on it is affected.
            foreach (var userId in p.PhoneChangedUserIds)
                foreach (var c in db.Childs.Where(c => c.UserId == userId).Select(c => new { c.Id, c.ClinicId }).ToList())
                    rows.Add(FinancialAudit.Row("PatientEdit", clinicId: c.ClinicId, childId: c.Id,
                        detail: new Dictionary<string, object?> { ["Phone"] = "changed" }));

            const string insert = "INSERT INTO `financialaudit` (`At`,`Action`,`DoctorId`,`ClinicId`,`ChildId`,`ScheduleId`,"
                                + "`ActorUserId`,`ActorRole`,`ActorSource`,`Endpoint`,`ClientVersion`,`Detail`) VALUES ";
            const int perInsert = 40;
            var result = new List<(string, object?[])>();
            for (int from = 0; from < rows.Count; from += perInsert)
            {
                var sql = new StringBuilder(insert);
                var args = new List<object?>();
                foreach (var r in rows.Skip(from).Take(perInsert))
                {
                    var values = new object?[] { r.At, r.Action, r.DoctorId, r.ClinicId, r.ChildId, r.ScheduleId,
                                                 r.ActorUserId, r.ActorRole, r.ActorSource, r.Endpoint, r.ClientVersion, r.Detail };
                    sql.Append(args.Count == 0 ? "(" : ",(")
                       .Append(string.Join(",", values.Select((_, i) => "{" + (args.Count + i) + "}")))
                       .Append(')');
                    args.AddRange(values);
                }
                result.Add((sql.ToString(), args.ToArray()));
            }
            return result;
        }

        private static Dictionary<string, object?> Changes(EntityEntry e, string[] fields)
        {
            var d = new Dictionary<string, object?>();
            foreach (var f in fields)
                if (Changed(e, f)) d[f] = new { from = Show(e.OriginalValues[f]), to = Show(e.CurrentValues[f]) };
            return d;
        }

        // Empty and missing mean the same to a reader: null = "" and null = false are not changes.
        private static bool Changed(EntityEntry e, string field)
        {
            static object? Plain(object? v) => v is "" || v is false ? null : v;
            return !Equals(Plain(e.OriginalValues[field]), Plain(e.CurrentValues[field]));
        }

        private static object? Show(object? v) =>
            v is DateTime t ? t.ToString(t.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss") : v;

        // A deadlock cancels the caller's whole transaction. Hiding it would report work as saved that was not.
        private static bool TransactionIsDead(Context db, Exception ex) =>
            db.Database.CurrentTransaction != null && ex is DbException { SqlState: "40001" };

        private static void NotWritten(Exception ex) =>
            Console.WriteLine($"[PATIENT-LOG] not written: {ex.GetType().Name} {(ex as DbException)?.SqlState}");
    }
}
