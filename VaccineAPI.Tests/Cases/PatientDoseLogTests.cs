using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using VaccineAPI.Controllers;
using VaccineAPI.ModelDTO;
using VaccineAPI.Models;
using VaccineAPI.Services;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases
{
    /// <summary>PATIENT_DOSE_LOG_SPEC.md: every registration, patient edit and dose change leaves a row with old and new values.</summary>
    [Collection("AuthStatics")]
    public class PatientDoseLogTests : IDisposable
    {
        private readonly IHttpContextAccessor? _saved = AuthContext.Accessor;
        private readonly StockWorld _w;

        public PatientDoseLogTests()
        {
            FeatureFlags.ResetCache();      // a switch left on by an earlier test would log the seeding below
            _w = new StockWorld();
            Switch(true);
            SignIn(new AuthIdentity { UserId = 77, Role = "DOCTOR", DoctorId = _w.DoctorId });
        }

        public void Dispose() { AuthContext.Accessor = _saved; FeatureFlags.ResetCache(); _w.Dispose(); }

        private void Switch(bool on)
        {
            using var db = _w.NewContext();
            var f = db.FeatureFlags.FirstOrDefault(x => x.FlagKey == FinancialAudit.Flag);
            if (f == null) db.FeatureFlags.Add(f = new FeatureFlag { FlagKey = FinancialAudit.Flag });
            f.IsOn = on;
            db.SaveChanges();
            FeatureFlags.ResetCache();
        }

        private static void SignIn(AuthIdentity? id)
        {
            var http = new DefaultHttpContext();
            http.Request.Method = "PUT"; http.Request.Path = "/api/schedule/child-schedule";
            if (id != null) http.Items["auth.identity"] = id;
            AuthContext.Accessor = new HttpContextAccessor { HttpContext = http };
        }

        private List<FinancialAuditRow> Rows(params string[] actions)
        {
            using var db = _w.NewContext();
            return db.FinancialAudit.AsNoTracking().OrderBy(x => x.Id).ToList()
                .Where(x => actions.Length == 0 || actions.Contains(x.Action)).ToList();
        }

        private void Save(Action<Context> change)
        {
            using var db = _w.NewContext();
            db.BypassInventoryWriterCheck = true;
            change(db);
            db.SaveChanges();
        }

        private static JObject Detail(FinancialAuditRow r) => JObject.Parse(r.Detail!);

        [Fact]
        public void DoseChange_HoldsOnlyTheChangedFields_BeforeAndAfter_AndWhoDidIt()
        {
            Save(db =>
            {
                var s = db.Schedules.First(x => x.Id == _w.Schedule1Id);
                s.IsDone = true; s.GivenDate = new DateTime(2023, 10, 29); s.BrandId = _w.BrandId;
            });
            var r = Assert.Single(Rows());
            Assert.Equal("DoseChange", r.Action);
            Assert.Equal((_w.ChildId, _w.Schedule1Id), (r.ChildId!.Value, r.ScheduleId!.Value));
            Assert.Equal((77L, "DOCTOR", "token", _w.DoctorId), (r.ActorUserId!.Value, r.ActorRole, r.ActorSource, r.DoctorId!.Value));
            Assert.Equal("PUT /api/schedule/child-schedule", r.Endpoint);
            Assert.True((DateTime.UtcNow - r.At).Duration() < TimeSpan.FromMinutes(1));
            var d = Detail(r);
            Assert.Equal(new[] { "BrandId", "DoseId", "GivenDate", "IsDone" }, d.Properties().Select(p => p.Name).OrderBy(x => x));
            Assert.False((bool)d["IsDone"]!["from"]!); Assert.True((bool)d["IsDone"]!["to"]!);
            Assert.Equal(JTokenType.Null, d["GivenDate"]!["from"]!.Type);
            Assert.Contains("\"to\":\"2023-10-29\"", r.Detail);

            // Editing the date of a dose that is already given shows the old date
            Save(db => db.Schedules.First(x => x.Id == _w.Schedule1Id).GivenDate = new DateTime(2023, 11, 1));
            Assert.Equal("{\"GivenDate\":{\"from\":\"2023-10-29\",\"to\":\"2023-11-01\"},\"DoseId\":" + _w.Dose1Id + "}", Rows().Last().Detail);
        }

        [Fact]
        public void NothingChanged_OrOnlyFieldsOutsideTheLog_WritesNothing()
        {
            Save(db =>
            {
                var s = db.Schedules.First(x => x.Id == _w.Schedule1Id);
                db.Entry(s).State = EntityState.Modified;        // saved again as it was
                s.IsSkip = false;                                 // was null
                s.AlertSentAt = DateTime.UtcNow;                  // WhatsApp stamp
                db.Childs.First(c => c.Id == _w.ChildId).City = "Lahore";
            });
            Assert.Empty(Rows());
        }

        [Fact]
        public void SwitchOff_WritesNothing_AndNoSignIn_IsRecordedAsNone()
        {
            Switch(false);
            Save(db => db.Schedules.First(x => x.Id == _w.Schedule1Id).Date = new DateTime(2027, 1, 1));
            Assert.Empty(Rows());
            Switch(true); SignIn(null);
            Save(db => db.Schedules.First(x => x.Id == _w.Schedule1Id).Date = new DateTime(2027, 2, 1));
            var r = Assert.Single(Rows());
            Assert.Equal("none", r.ActorSource); Assert.Null(r.ActorUserId); Assert.Null(r.ActorRole);
        }

        [Fact]
        public void Register_IsOneRow_PlusOnlyTheDosesAlreadyGiven()
        {
            long id = 0;
            using (var db = _w.NewContext())
            {
                var c = new Child { Name = "New Kid", FatherName = "Dad", CNIC = "SECRET-1", Email = "a@b.c", DOB = new DateTime(2026, 11, 2), Type = "regular",
                                    ClinicId = _w.ClinicA, UserId = db.Users.First(u => u.UserType == "PARENT").Id, AddedByPaId = 5 };
                db.Childs.Add(c); db.SaveChanges(); id = c.Id;
                var due = new Schedule { ChildId = id, DoseId = _w.Dose1Id, Date = new DateTime(2027, 1, 1) };
                db.Schedules.AddRange(due, new Schedule { ChildId = id, DoseId = _w.Dose2Id, Date = new DateTime(2026, 11, 2), IsDone = true, GivenDate = new DateTime(2026, 11, 2) });
                db.SaveChanges();
                due.Date = new DateTime(2027, 1, 9); db.SaveChanges();      // still building the schedule
            }
            var rows = Rows();
            Assert.Equal(new[] { "PatientRegister", "DoseAdd" }, rows.Select(r => r.Action));
            Assert.All(rows, r => Assert.Equal(id, r.ChildId));
            Assert.Equal(_w.ClinicA, rows[0].ClinicId);
            Assert.Contains("New Kid", rows[0].Detail); Assert.Contains("2026-11-02", rows[0].Detail); Assert.Contains("\"AddedByPaId\":5", rows[0].Detail);
            Assert.DoesNotContain("SECRET-1", rows[0].Detail); Assert.DoesNotContain("a@b.c", rows[0].Detail);
            Assert.True(rows[1].ScheduleId > 0);

            // A later request on the same child is logged normally
            Save(db => db.Schedules.First(s => s.ChildId == id && !s.IsDone).Date = new DateTime(2027, 3, 3));
            Assert.Equal("DoseChange", Rows().Last().Action);
        }

        [Fact]
        public void PatientEdit_ShowsNames_ButOnlySaysThatPrivateFieldsChanged()
        {
            Save(db =>
            {
                var c = db.Childs.First(x => x.Id == _w.ChildId);
                c.Name = "Kid Two"; c.DOB = new DateTime(2023, 3, 31); c.CNIC = "61101-1234567-1"; c.Email = "new@mail.com";
            });
            var r = Assert.Single(Rows("PatientEdit"));
            var d = Detail(r);
            Assert.Equal("Kid", (string)d["Name"]!["from"]!); Assert.Equal("Kid Two", (string)d["Name"]!["to"]!);
            Assert.Contains("\"to\":\"2023-03-31\"", r.Detail);
            Assert.Equal("changed", (string)d["CNIC"]!); Assert.Equal("changed", (string)d["Email"]!);
            Assert.DoesNotContain("61101", r.Detail); Assert.DoesNotContain("mail.com", r.Detail);
        }

        [Fact]
        public void PhoneChange_IsLoggedForEveryChildOnTheAccount_WithoutTheNumber()
        {
            Save(db =>
            {
                var c = db.Childs.AsNoTracking().First(x => x.Id == _w.ChildId);
                c.Id = 0; c.Name = "Sibling"; db.Childs.Add(c);
            });
            Save(db => db.Users.First(u => u.UserType == "PARENT").MobileNumber = "3111111111");
            Save(db => db.Users.First(u => u.UserType == "DOCTOR").MobileNumber = "3222222222");     // staff account: not a patient edit
            var rows = Rows("PatientEdit");
            Assert.Equal(2, rows.Count);
            Assert.Equal(2, rows.Select(r => r.ChildId).Distinct().Count());
            Assert.All(rows, r => Assert.Equal("{\"Phone\":\"changed\"}", r.Detail));

            // One sibling moved to a new account with another number
            Save(db =>
            {
                var u = new User { MobileNumber = "3333333333", CountryCode = "92", Password = "x", UserType = "PARENT" };
                db.Childs.First(x => x.Id == _w.ChildId).User = u;
            });
            var last = Rows("PatientEdit").Last();
            Assert.Equal((_w.ChildId, "{\"Phone\":\"changed\"}"), (last.ChildId!.Value, last.Detail));
        }

        [Fact]
        public void AddAndDelete_AreLogged_AndADeletedPatientLeavesTheGivenDosesOnly()
        {
            Save(db => db.Schedules.Add(new Schedule { ChildId = _w.ChildId, DoseId = _w.Dose1Id, Date = new DateTime(2028, 1, 1) }));
            var add = Assert.Single(Rows("DoseAdd"));
            Assert.True(add.ScheduleId > 0); Assert.Equal(_w.Dose1Id, (long)Detail(add)["DoseId"]!);

            Save(db => db.Schedules.Remove(db.Schedules.First(s => s.Id == add.ScheduleId)));
            Assert.Equal(add.ScheduleId, Assert.Single(Rows("DoseDelete")).ScheduleId);

            Save(db => { var s = db.Schedules.First(x => x.Id == _w.Schedule1Id); s.IsDone = true; s.GivenDate = new DateTime(2023, 5, 14); });
            Save(db =>
            {
                var c = db.Childs.Include(x => x.Schedules).First(x => x.Id == _w.ChildId);
                db.Schedules.RemoveRange(c.Schedules); db.Childs.Remove(c);
            });
            Assert.Contains("\"Name\":\"Kid\"", Assert.Single(Rows("PatientDelete")).Detail);
            var given = Rows("DoseDelete").Last();
            Assert.Equal(2, Rows("DoseDelete").Count);                       // the due dose of the deleted child is not listed
            Assert.Equal(_w.Schedule1Id, given.ScheduleId); Assert.Contains("2023-05-14", given.Detail);
        }

        [Fact]
        public void ABrokenLogTable_NeverStopsTheSave_NowOrLater()
        {
            using var db = _w.NewContext();
            db.BypassInventoryWriterCheck = true;
            db.Database.ExecuteSqlRaw("DROP TABLE financialaudit");
            db.Schedules.First(x => x.Id == _w.Schedule1Id).Date = new DateTime(2027, 5, 5);
            db.SaveChanges();
            db.Schedules.First(x => x.Id == _w.Schedule2Id).Date = new DateTime(2027, 6, 6);
            db.SaveChanges();                                                 // same Context: nothing left over from the failed log
            using var check = _w.NewContext();
            Assert.Equal(new DateTime(2027, 5, 5), check.Schedules.First(x => x.Id == _w.Schedule1Id).Date);
            Assert.Equal(new DateTime(2027, 6, 6), check.Schedules.First(x => x.Id == _w.Schedule2Id).Date);
        }

        [Fact]
        public async Task ACancelledTransactionLeavesNoLog_AndTheAsyncSaveLogsToo()
        {
            using (var db = _w.NewContext())
            {
                using var tx = db.Database.BeginTransaction();
                db.Schedules.First(x => x.Id == _w.Schedule1Id).Date = new DateTime(2027, 7, 7);
                db.SaveChanges();
                tx.Rollback();
            }
            Assert.Empty(Rows());
            using (var db = _w.NewContext())
            {
                db.Schedules.First(x => x.Id == _w.Schedule1Id).Date = new DateTime(2027, 8, 8);
                await db.SaveChangesAsync();
            }
            Assert.Contains("2027-08-08", Assert.Single(Rows("DoseChange")).Detail);
        }

        [Fact]
        public void ManyRowsAtOnce_AreAllWritten()
        {
            Save(db =>
            {
                for (int i = 0; i < 95; i++)
                    db.Schedules.Add(new Schedule { ChildId = _w.ChildId, DoseId = _w.Dose1Id, Date = new DateTime(2028, 1, 1).AddDays(i) });
            });
            var rows = Rows("DoseAdd");
            Assert.Equal(95, rows.Count);
            Assert.Equal(95, rows.Select(r => r.ScheduleId).Distinct().Count());
        }
    }
}
