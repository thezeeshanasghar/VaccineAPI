using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using VaccineAPI;
using VaccineAPI.Controllers;
using VaccineAPI.Models;
using VaccineAPI.Services;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases
{
    // One receipt, several patients (ONE_RECEIPT_SEVERAL_PATIENTS_SPEC.md).
    [Collection("AuthStatics")]
    public sealed class OneReceiptTests : IDisposable
    {
        private static readonly DateTime Day = new DateTime(2026, 12, 5);
        private readonly StockWorld w = new StockWorld();
        private readonly long amir, sapna, amirUser, doctorUser;

        private sealed class Visit { public long Child, Dose, Invoice; }

        public OneReceiptTests()
        {
            FeatureFlags.ResetCache();
            using var db = w.NewContext();
            long NewPa(string name)
            {
                var u = new User { MobileNumber = "35" + Guid.NewGuid().ToString("N")[..8], Password = "x", UserType = "PA", CountryCode = "92" };
                db.Users.Add(u); db.SaveChanges();
                var pa = new PersonalAssistant { Name = name, DoctorId = w.DoctorId, UserId = u.Id, IsActive = true };
                db.PersonalAssistant.Add(pa); db.SaveChanges();
                return pa.Id;
            }
            amir = NewPa("Amir"); sapna = NewPa("Sapna");
            amirUser = db.PersonalAssistant.Single(p => p.Id == amir).UserId;
            doctorUser = db.Doctors.Single(d => d.Id == w.DoctorId).UserId;
            db.PaymentProofStarts.Add(new PaymentProofStart { DoctorId = w.DoctorId, StartDay = new DateTime(2026, 12, 1), SetAt = DateTime.UtcNow });
            db.FeatureFlags.Add(new FeatureFlag { FlagKey = FinancialAudit.Flag, IsOn = true });
            db.SaveChanges();
            FeatureFlags.ResetCache();
        }

        public void Dispose() { w.Dispose(); FeatureFlags.ResetCache(); }

        // ---- world

        // A new patient with one given dose on an open invoice. invoice: the dose price plus `visitFee`.
        private Visit Patient(string name, decimal amount, DateTime? day = null, long? pa = null, string mode = "Online", decimal visitFee = 0, bool invoice = true)
        {
            using var db = w.NewContext();
            db.BypassInventoryWriterCheck = true;
            var d = day ?? Day;
            var c = new Child { Name = name, ClinicId = w.ClinicA, UserId = db.Childs.Single(x => x.Id == w.ChildId).UserId, DOB = d.AddYears(-1) };
            db.Childs.Add(c); db.SaveChanges();
            InvoiceSubmission? inv = null;
            if (invoice)
            {
                inv = new InvoiceSubmission { ChildId = c.Id, DoctorId = w.DoctorId, PaId = pa ?? amir, ClinicId = w.ClinicA, InvoiceDate = d, SubmittedAt = DateTime.UtcNow, TotalAmount = amount + visitFee, PaymentMode = mode };
                db.InvoiceSubmissions.Add(inv); db.SaveChanges();
            }
            var s = new Schedule { ChildId = c.Id, DoseId = w.Dose1Id, Date = d, IsDone = true, GivenDate = d, IsPaymentCollected = true, PaymentMode = mode, Amount = (int)amount, PaymentCollectorPaId = pa ?? amir, InvoiceSubmissionId = inv?.Id };
            db.Schedules.Add(s); db.SaveChanges();
            return new Visit { Child = c.Id, Dose = s.Id, Invoice = inv?.Id ?? 0 };
        }

        private AuthIdentity Amir => new AuthIdentity { UserId = amirUser, Role = "PA", DoctorId = w.DoctorId, PaId = amir };
        private AuthIdentity Sapna => new AuthIdentity { UserId = 901, Role = "PA", DoctorId = w.DoctorId, PaId = sapna };
        private AuthIdentity Doctor => new AuthIdentity { UserId = doctorUser, Role = "DOCTOR", DoctorId = w.DoctorId };

        private T Call<T>(AuthIdentity? who, Func<PaymentProofController, T> f)
        {
            using var db = w.NewContext();
            var ctx = new DefaultHttpContext();
            if (who != null) ctx.Items["auth.identity"] = who;
            AuthContext.Accessor = new HttpContextAccessor { HttpContext = ctx };
            return f(new PaymentProofController(db) { ControllerContext = new ControllerContext { HttpContext = ctx } });
        }

        private static JObject Json(IActionResult r) => JObject.FromObject(((ObjectResult)r).Value!);
        private static int Code(IActionResult r) => ((ObjectResult)r).StatusCode ?? 200;

        private static IFormFile Photo(byte tag)
        {
            var b = new byte[2000];
            b[0] = 0xFF; b[1] = 0xD8; b[2] = 0xFF; b[3] = 0xE0; b[100] = tag;
            return new FormFile(new MemoryStream(b), 0, b.Length, "image", "p.jpg");
        }

        private JObject Upload(AuthIdentity who, byte tag, string? amount, params Visit[] v) =>
            Json(Call(who, c => c.Upload(Photo(tag), string.Join(",", v.Select(x => x.Dose)), null, amount).GetAwaiter().GetResult()));

        // Uploads and returns the picture id.
        private string Took(byte tag, string? amount, params Visit[] v)
        {
            var r = Upload(Amir, tag, amount, v);
            Assert.True((bool)r["IsSuccess"]!, (string?)r["Message"]);
            return (string)r["ResponseData"]!["ProofId"]!;
        }

        private JObject Join(AuthIdentity who, string proof, params Visit[] v) =>
            Json(Call(who, c => c.Join(proof, new PaymentProofController.JoinDTO { ScheduleIds = v.Select(x => x.Dose).ToList() })));
        private void Joined(string proof, params Visit[] v) { var r = Join(Amir, proof, v); Assert.True((bool)r["IsSuccess"]!, (string?)r["Message"]); }

        private JObject Separate(string proof, long child) => Json(Call(Doctor, c => c.Separate(proof, new PaymentProofController.SeparateDTO { ChildId = child })));
        private JObject Confirm(string proof, decimal? bank = null) => Json(Call(Doctor, c => c.ConfirmTransfer(proof, new PaymentProofController.ConfirmTransferDTO { BankAmount = bank })));
        private JObject NewPhoto(string proof) => Json(Call(Doctor, c => c.NewPhoto(proof, null)));
        private JArray Compare(string proof) => (JArray)Json(Call(Doctor, c => c.Compare(proof)))["ResponseData"]!;
        private JObject Mine() => (JObject)Json(Call(Amir, c => c.Mine()))["ResponseData"]!;

        // The doctor's row for one invoice.
        private JToken Row(Visit v, bool newScreen = true) => Json(Call(Doctor, c => c.Status(newScreen)))["ResponseData"]!["Invoices"]!.Single(i => (long)i["InvoiceSubmissionId"]! == v.Invoice);

        private static void Refused(JObject r, string part) { Assert.False((bool)r["IsSuccess"]!); Assert.Contains(part, (string)r["Message"]!); }
        private static void Ok(JObject r) => Assert.True((bool)r["IsSuccess"]!, (string?)r["Message"]);

        private void Change(Action<Context> f) { using var db = w.NewContext(); db.BypassInventoryWriterCheck = true; f(db); db.SaveChanges(); }
        private T Ask<T>(Func<Context, T> f) { using var db = w.NewContext(); return f(db); }
        private bool IsConfirmed(Visit v) => Ask(db => db.InvoiceSubmissions.Single(i => i.Id == v.Invoice).IsConfirmedByDoctor);

        // ---- the amount on the receipt

        [Fact]
        public void An_old_app_without_an_amount_still_uploads_and_the_doctor_sees_not_typed()
        {
            var a = Patient("Ali", 9500);
            Took(1, null, a);
            var t = Row(a)["Transfer"]!;
            Assert.Equal("NotTyped", (string)t["Verdict"]!);
            Assert.Equal(JTokenType.Null, t["Difference"]!.Type);
            Assert.Equal(9500m, (decimal)t["Total"]!);
        }

        [Theory]
        [InlineData("0")] [InlineData("-5")] [InlineData("abc")] [InlineData("10000000")] [InlineData("0.001")] [InlineData("1e5")]
        public void A_wrong_amount_is_refused_and_nothing_is_stored(string amount)
        {
            var a = Patient("Ali", 9500);
            Refused(Upload(Amir, 1, amount, a), "Type the amount");
            Assert.Equal(0, Ask(db => db.PaymentProofs.Count()));
        }

        [Fact]
        public void Commas_and_paisa_are_read()
        {
            var a = Patient("Ali", 31591);
            Took(1, " 31,591.56 ", a);
            Assert.Equal(31591.56m, Ask(db => db.PaymentProofs.Single().ReceiptAmount));
        }

        [Theory]
        [InlineData(9989, "Short")] [InlineData(9990, "Covered")] [InlineData(10000, "Covered")] [InlineData(10100, "Covered")] [InlineData(10101, "Over")]
        public void Receipt_against_the_invoices(int receipt, string verdict)
        {
            var a = Patient("Ali", 8500, visitFee: 1500);   // invoice 10,000: the visit fee counts
            Took(1, receipt.ToString(), a);
            var t = Row(a)["Transfer"]!;
            Assert.Equal(verdict, (string)t["Verdict"]!);
            Assert.Equal(receipt - 10000m, (decimal)t["Difference"]!);
        }

        [Fact]
        public void A_part_cash_visit_gets_no_amount_check()
        {
            var a = Patient("Ali", 5000);
            Change(db => db.Schedules.Add(new Schedule { ChildId = a.Child, DoseId = w.Dose2Id, Date = Day, IsDone = true, GivenDate = Day, IsPaymentCollected = true, PaymentMode = "Cash", Amount = 2000, PaymentCollectorPaId = amir, InvoiceSubmissionId = a.Invoice }));
            Took(1, "3000", a);
            Assert.True((bool)Row(a)["Mixed"]!);
            Assert.Equal(JTokenType.Null, Row(a)["Transfer"]!["Verdict"]!.Type);
        }

        // ---- same transfer (T1)

        [Fact]
        public void Three_patients_on_one_transfer_share_one_picture_and_add_up()
        {
            Visit a = Patient("Ali", 10000), b = Patient("Bilal", 12000), c = Patient("Chand", 9592);
            var proof = Took(1, "31591.56", a);
            var offer = Mine()["Transfers"]!.Single();
            Assert.Equal(proof, (string)offer["ProofId"]!);
            Assert.Equal(21591.56m, (decimal)offer["Left"]!);
            Assert.Equal("Ali", (string)offer["Names"]!);

            Joined(proof, b);
            Assert.Equal("Ali + 1 more", (string)Mine()["Transfers"]!.Single()["Names"]!);
            var last = Join(Amir, proof, c);
            Assert.Equal(3, (int)last["ResponseData"]!["Patients"]!);
            Assert.Equal(0m, (decimal)last["ResponseData"]!["Left"]!);
            Assert.Empty(Mine()["Transfers"]!);      // nothing left on the receipt

            foreach (var v in new[] { a, b, c })
            {
                var r = Row(v);
                Assert.Equal("Screenshot", (string)r["ProofStatus"]!);
                Assert.Equal(proof, (string)r["ProofId"]!);
                Assert.Equal(JTokenType.Null, r["SamePictureAs"]!.Type);   // the same transfer is not a warning
                Assert.Equal("Covered", (string)r["Transfer"]!["Verdict"]!);
                Assert.Equal(31592m, (decimal)r["Transfer"]!["Total"]!);
                Assert.Equal(new[] { "Ali", "Bilal", "Chand" }, r["Transfer"]!["Patients"]!.Select(p => (string)p["Name"]!));
            }
            Assert.Equal(1, Ask(db => db.PaymentProofImages.Count()));
            Assert.Equal(2, Ask(db => db.FinancialAudit.Count(x => x.Action == "PaymentProofJoined" && x.ActorUserId == amirUser)));
            Assert.All(Mine()["Items"]!, i => { Assert.True((bool)i["HasPhoto"]!); Assert.Equal(3, (int)i["Patients"]!); });
        }

        [Fact]
        public void A_second_tap_on_same_transfer_changes_nothing()
        {
            Visit a = Patient("Ali", 5000), b = Patient("Bilal", 5000);
            var proof = Took(1, "10000", a);
            Joined(proof, b); Joined(proof, b);
            Assert.Equal(2, Ask(db => db.PaymentProofLinks.Count()));
        }

        [Fact]
        public void Join_refusals()
        {
            Visit a = Patient("Ali", 5000), other = Patient("Bilal", 5000, pa: sapna), cash = Patient("Cash", 5000, mode: "Cash"),
                  late = Patient("Late", 5000, day: Day.AddDays(1)), has = Patient("Has", 5000), done = Patient("Done", 5000), free = Patient("Free", 5000);
            var proof = Took(1, "20000", a);
            Took(2, "5000", has);
            Change(db => db.InvoiceSubmissions.Single(i => i.Id == done.Invoice).IsConfirmedByDoctor = true);

            Refused(Join(Amir, proof, other), "Only the PA who collected");
            Refused(Join(Amir, proof, cash), "not an Online payment");
            Refused(Join(Amir, proof, late), "another day");
            Refused(Join(Amir, proof, has), "already has a screenshot");
            Refused(Join(Amir, proof, done), "already confirmed this payment");
            Refused(Join(Amir, proof), "No payment chosen");
            Assert.Equal(403, Code(Call(Sapna, c => c.Join(proof, new PaymentProofController.JoinDTO { ScheduleIds = new List<long> { other.Dose } }))));
            Assert.Equal(404, Code(Call(Amir, c => c.Join("nope", new PaymentProofController.JoinDTO { ScheduleIds = new List<long> { free.Dose } }))));

            Ok(NewPhoto(proof));
            Refused(Join(Amir, proof, free), "no usable screenshot");
            Took(3, "20000", a);
            var second = Ask(db => db.PaymentProofs.Single(p => p.UnlinkedAt == null && p.ChildId == a.Child).Id);
            Change(db => db.InvoiceSubmissions.Single(i => i.Id == a.Invoice).IsConfirmedByDoctor = true);
            Refused(Join(Amir, second, free), "already confirmed that transfer");
            Change(db => { db.InvoiceSubmissions.Single(i => i.Id == a.Invoice).IsConfirmedByDoctor = false; PaymentProofCleanupService.RunOnce(db, DateTime.UtcNow.AddDays(8)); });
            Refused(Join(Amir, second, free), "no usable screenshot");
            Assert.Equal(0, Ask(db => db.PaymentProofLinks.Count(l => l.ScheduleId == free.Dose)));
        }

        [Fact]
        public void Offers_are_the_PAs_own_open_transfers_with_money_left()
        {
            Visit full = Patient("Full", 5000), untyped = Patient("Untyped", 5000), small = Patient("Small", 5000), left = Patient("Left", 5000), done = Patient("Done", 5000);
            Took(1, "5000", full); Took(2, null, untyped); Took(3, "5100", small); Took(4, "5101", left); Took(5, "9000", done);
            Change(db => db.InvoiceSubmissions.Single(i => i.Id == done.Invoice).IsConfirmedByDoctor = true);
            Assert.Equal(new[] { "Left" }, Mine()["Transfers"]!.Select(t => (string)t["Names"]!));
            Assert.Empty(Json(Call(Sapna, c => c.Mine()))["ResponseData"]!["Transfers"]!);
        }

        [Fact]
        public void At_most_five_offers_a_day_newest_first()
        {
            for (byte i = 1; i <= 7; i++) Took(i, "9000", Patient("P" + i, 5000));
            Took(8, "9000", Patient("Next day", 5000, day: Day.AddDays(1)));
            var names = Mine()["Transfers"]!.Select(t => (string)t["Names"]!).ToList();
            Assert.Equal(new[] { "Next day", "P7", "P6", "P5", "P4", "P3" }, names);
        }

        [Fact]
        public void An_ungive_after_the_join_changes_the_total_at_once()
        {
            Visit a = Patient("Ali", 5000), b = Patient("Bilal", 4000);
            var proof = Took(1, "9000", a);
            Joined(proof, b);
            Assert.Equal("Covered", (string)Row(a)["Transfer"]!["Verdict"]!);
            Change(db => { var s = db.Schedules.Single(x => x.Id == b.Dose); s.IsDone = false; s.GivenDate = null; s.IsPaymentCollected = false; s.InvoiceSubmissionId = null; });
            var t = Row(a)["Transfer"]!;
            Assert.Single(t["Patients"]!);
            Assert.Equal("Over", (string)t["Verdict"]!);
            Assert.Equal(4000m, (decimal)t["Difference"]!);
        }

        // ---- the same file again (T7)

        [Fact]
        public void The_same_file_for_the_next_patient_joins_the_first_transfer()
        {
            Visit a = Patient("Ali", 5000), b = Patient("Bilal", 5000);
            var proof = Took(1, null, a);
            var r = Upload(Amir, 1, "10000", b);
            Ok(r);
            Assert.Equal(proof, (string)r["ResponseData"]!["ProofId"]!);
            Assert.Equal("Ali", (string)r["ResponseData"]!["JoinedWith"]!);
            Assert.Equal(JTokenType.Null, r["ResponseData"]!["SamePictureAs"]!.Type);
            Assert.Equal(1, Ask(db => db.PaymentProofs.Count()));
            Assert.Equal("Covered", (string)Row(b)["Transfer"]!["Verdict"]!);
            Ok(Upload(Amir, 1, "10000", b));         // the app sends it again after a lost answer
            Assert.Equal(2, Ask(db => db.PaymentProofLinks.Count()));
        }

        [Fact]
        public void Screens_from_before_transfers_still_warn_about_the_same_picture()
        {
            Visit a = Patient("Ali", 5000), b = Patient("Bilal", 5000), alone = Patient("Alone", 5000);
            Took(1, null, a); Took(2, null, alone);
            Assert.StartsWith("Ali, ", (string)Upload(Amir, 1, null, b)["ResponseData"]!["SamePictureAs"]!);   // old PA app
            Assert.StartsWith("Bilal, ", (string)Row(a, newScreen: false)["SamePictureAs"]!);                   // old doctor screen
            Assert.StartsWith("Ali, ", (string)Row(b, newScreen: false)["SamePictureAs"]!);
            Assert.Equal(JTokenType.Null, Row(alone, newScreen: false)["SamePictureAs"]!.Type);
            Assert.Equal(JTokenType.Null, Row(a)["SamePictureAs"]!.Type);                                       // new screen shows the transfer
        }

        [Fact]
        public void The_same_file_is_stored_apart_and_red_when_confirmed_another_day_or_another_PA()
        {
            Visit a = Patient("Ali", 5000), after = Patient("After", 5000), late = Patient("Late", 5000, day: Day.AddDays(1)), other = Patient("Other", 5000, pa: sapna);
            Took(1, "5000", a);
            string? Same(JObject r) { Ok(r); return (string?)r["ResponseData"]!["SamePictureAs"]; }
            Assert.StartsWith("Ali", Same(Upload(Amir, 1, "5000", late)));
            Assert.StartsWith("Ali", Same(Upload(Sapna, 1, "5000", other)));
            Change(db => db.InvoiceSubmissions.Single(i => i.Id == a.Invoice).IsConfirmedByDoctor = true);
            Assert.StartsWith("Ali", Same(Upload(Amir, 1, "5000", after)));
            Assert.Equal(4, Ask(db => db.PaymentProofs.Count()));
            Assert.StartsWith("Ali", (string)Row(after)["SamePictureAs"]!);
            Assert.NotEqual(JTokenType.Null, Row(a)["SamePictureAs"]!.Type);
        }

        [Fact]
        public void One_upload_can_cover_several_patients_of_the_same_day_only()
        {
            Visit a = Patient("Ali", 5000), b = Patient("Bilal", 5000), late = Patient("Late", 5000, day: Day.AddDays(1));
            Refused(Upload(Amir, 1, "10000", a, late), "same day only");
            Took(1, "10000", a, b);
            Assert.Equal(2, Row(a)["Transfer"]!["Patients"]!.Count());
        }

        // ---- separate (T8)

        [Fact]
        public void Separate_the_first_patient_the_picture_stays_with_the_others()
        {
            Visit a = Patient("Ali", 5000), b = Patient("Bilal", 4000), c = Patient("Chand", 3000);
            var proof = Took(1, "7000", a);
            Joined(proof, b); Joined(proof, c);
            Ok(Separate(proof, a.Child));
            Assert.Equal("NoScreenshot", (string)Row(a)["ProofStatus"]!);
            Assert.Equal("Covered", (string)Row(b)["Transfer"]!["Verdict"]!);
            Assert.Equal(b.Child, Ask(db => db.PaymentProofs.Single().ChildId));
            Assert.False((bool)Mine()["Items"]!.Single(i => (long)i["ChildId"]! == a.Child)["HasPhoto"]!);
            Assert.Equal(5000m, Ask(db => db.InvoiceSubmissions.Single(i => i.Id == a.Invoice).TotalAmount));
            Assert.Equal(1, Ask(db => db.FinancialAudit.Count(x => x.Action == "PaymentProofSeparated" && x.ChildId == a.Child && x.ActorUserId == doctorUser)));

            Refused(Separate(proof, a.Child), "not on this screenshot");
            Ok(Separate(proof, c.Child));
            Refused(Separate(proof, b.Child), "one patient only");
        }

        [Fact]
        public void A_separated_patient_cannot_come_back_on_the_same_picture()
        {
            Visit a = Patient("Ali", 5000), b = Patient("Bilal", 5000);
            var proof = Took(1, "10000", a);
            Joined(proof, b);
            Ok(Separate(proof, b.Child));
            Refused(Join(Amir, proof, b), "separated this patient");
            var r = Upload(Amir, 1, "5000", b);       // the same file again: stored apart, red
            Ok(r);
            Assert.NotEqual(proof, (string)r["ResponseData"]!["ProofId"]!);
            Assert.StartsWith("Ali", (string)r["ResponseData"]!["SamePictureAs"]!);
            Assert.Single(Row(a)["Transfer"]!["Patients"]!);
        }

        [Fact]
        public void No_separate_after_that_patient_is_confirmed()
        {
            Visit a = Patient("Ali", 5000), b = Patient("Bilal", 5000);
            var proof = Took(1, "10000", a);
            Joined(proof, b);
            Change(db => db.InvoiceSubmissions.Single(i => i.Id == b.Invoice).IsConfirmedByDoctor = true);
            Refused(Separate(proof, b.Child), "already confirmed");
            Ok(Separate(proof, a.Child));
        }

        // ---- one Confirm (T5)

        [Fact]
        public void One_confirm_closes_every_invoice_and_shares_the_bank_amount()
        {
            Visit a = Patient("Ali", 10000), b = Patient("Bilal", 12000), c = Patient("Chand", 9592);
            var proof = Took(1, "31591.56", a);
            Joined(proof, b); Joined(proof, c);
            var r = Confirm(proof, 31591.56m);
            Ok(r);
            Assert.Equal("3 invoices confirmed.", (string)r["Message"]!);
            var bank = Ask(db => db.InvoiceSubmissions.Where(i => i.BankAmount != null).ToDictionary(i => i.Id, i => i.BankAmount!.Value));
            Assert.Equal(10000m, bank[a.Invoice]);
            Assert.Equal(11999.56m, bank[b.Invoice]);     // the difference sits on the largest
            Assert.Equal(9592m, bank[c.Invoice]);
            Assert.True(IsConfirmed(a) && IsConfirmed(b) && IsConfirmed(c));
            Assert.Equal(3, Ask(db => db.FinancialAudit.Count(x => x.Action == "Confirm")));
            Refused(Confirm(proof, 1m), "already confirmed");
            Assert.All(Row(a)["Transfer"]!["Patients"]!, p => Assert.True((bool)p["Confirmed"]!));
        }

        [Fact]
        public void One_refused_invoice_confirms_none_and_names_the_patient()
        {
            Visit a = Patient("Ali", 5000), b = Patient("Bilal", 5000), c = Patient("Chand", 5000, invoice: false);
            var proof = Took(1, "15000", a);
            Joined(proof, b); Joined(proof, c);
            Refused(Confirm(proof, 15000), "Chand: no invoice yet");
            Assert.False(IsConfirmed(a) || IsConfirmed(b));
            Ok(Separate(proof, c.Child));

            // A PA ungave one of Bilal's two vaccines and the doctor has not decided it.
            Change(db =>
            {
                var s2 = new Schedule { ChildId = b.Child, DoseId = w.Dose2Id, Date = Day };
                db.Schedules.Add(s2); db.SaveChanges();
                db.PaActivityLogs.Add(new PaActivityLog { PaId = amir, DoctorId = w.DoctorId, PatientId = b.Child, ActionCode = UngiveReversalGuard.Code, IsReversal = true,
                    Notes = "ScheduleId: " + s2.Id + " | InvoiceSubmissionId: " + b.Invoice + " | Amount: 500" });
            });
            Refused(Confirm(proof, 10000), "Bilal: A PA ungave a vaccine");
            Assert.False(IsConfirmed(a) || IsConfirmed(b));
            Assert.Null(Ask(db => db.InvoiceSubmissions.Single(x => x.Id == a.Invoice).BankAmount));
        }

        [Fact]
        public void An_invoice_confirmed_before_is_skipped_and_keeps_its_bank_amount()
        {
            Visit a = Patient("Ali", 5000), b = Patient("Bilal", 4000);
            var proof = Took(1, "9000", a);
            Joined(proof, b);
            Change(db => { var i = db.InvoiceSubmissions.Single(x => x.Id == a.Invoice); i.IsConfirmedByDoctor = true; i.BankAmount = 5000; });
            Ok(Confirm(proof, 9000));
            Assert.Equal(5000m, Ask(db => db.InvoiceSubmissions.Single(i => i.Id == a.Invoice).BankAmount));
            Assert.Equal(4000m, Ask(db => db.InvoiceSubmissions.Single(i => i.Id == b.Invoice).BankAmount));
        }

        [Fact]
        public void Bank_amount_shares_always_add_up()
        {
            var inv = new (long, decimal)[] { (1, 5000m), (2, 9000m), (3, 2000m) };
            foreach (var bank in new[] { 16000m, 15990.44m, 20000m, 6500m, 0m })
            {
                var s = PaymentProofService.ShareBankAmount(inv, bank);
                Assert.Equal(bank, s.Values.Sum());
                Assert.All(s.Values, v => Assert.True(v >= 0));
            }
            Assert.Equal(new Dictionary<long, decimal> { [1] = 5000, [2] = 8990.44m, [3] = 2000 }, PaymentProofService.ShareBankAmount(inv, 15990.44m));
        }

        [Fact]
        public void Join_and_confirm_wait_for_each_other()
        {
            Visit a = Patient("Ali", 5000), b = Patient("Bilal", 5000);
            var proof = Took(1, "10000", a);
            Task<JObject> second;
            using (var taken = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var first = Task.Run(() => { lock (PaymentProofService.LockFor(w.DoctorId)) { taken.Set(); release.Wait(); } });
                taken.Wait();
                second = Task.Run(() => Join(Amir, proof, b));
                Assert.False(second.Wait(300));       // the doctor's confirm is running: the PA's tap waits
                Change(db => db.InvoiceSubmissions.Single(i => i.Id == a.Invoice).IsConfirmedByDoctor = true);
                release.Set();
                first.Wait();
            }
            Refused(second.Result, "already confirmed that transfer");
        }

        // ---- new photo for a whole transfer

        [Fact]
        public void A_new_photo_for_a_transfer_is_one_row_and_one_picture_for_all()
        {
            Visit a = Patient("Ali", 5000), b = Patient("Bilal", 4000);
            var proof = Took(1, "9000", a);
            Joined(proof, b);
            Ok(NewPhoto(proof));
            var item = Mine()["Items"]!.Single();
            Assert.Equal("Ali + 1 more", (string)item["Name"]!);
            Assert.Equal(9000m, (decimal)item["Amount"]!);
            Assert.Equal(1, (int)Mine()["NeededCount"]!);
            Assert.Equal(new[] { a.Dose, b.Dose }, item["ScheduleIds"]!.Select(x => (long)x));

            Refused(Upload(Amir, 1, "9000", a, b), "different picture");
            var again = Took(2, "9000", a, b);
            Assert.Equal(again, (string)Row(b)["ProofId"]!);
            Assert.NotNull(Ask(db => db.PaymentProofs.Single(p => p.Id == proof).UnlinkedAt));
        }

        [Fact]
        public void A_new_photo_for_one_patient_only_leaves_the_other_still_asked_then_same_transfer_works()
        {
            Visit a = Patient("Ali", 5000), b = Patient("Bilal", 4000);
            var proof = Took(1, "9000", a);
            Joined(proof, b);
            Ok(NewPhoto(proof));
            var again = Took(2, "9000", a);           // the web page of one patient sends that patient only
            Assert.Equal("Screenshot", (string)Row(a)["ProofStatus"]!);
            Assert.Equal("NewPhotoAsked", (string)Row(b)["ProofStatus"]!);
            Joined(again, b);
            Assert.Equal("Covered", (string)Row(b)["Transfer"]!["Verdict"]!);
            Assert.NotNull(Ask(db => db.PaymentProofs.Single(p => p.Id == proof).UnlinkedAt));
        }

        // ---- compare (T6)

        [Fact]
        public void Compare_shows_other_pictures_of_the_same_PA_day_and_amount()
        {
            Visit a = Patient("Ali", 5000), sameTotal = Patient("Total", 5000), sameReceipt = Patient("Receipt", 7000), different = Patient("Different", 6000),
                  late = Patient("Late", 5000, day: Day.AddDays(1)), other = Patient("Other", 5000, pa: sapna);
            var proof = Took(1, "7000", a);
            Took(2, null, sameTotal); Took(3, "7000", sameReceipt); Took(4, "6000", different); Took(5, "7000", late);
            Ok(Upload(Sapna, 6, "7000", other));
            var c = Compare(proof);
            Assert.Equal(new[] { "Receipt", "Total" }, c.Select(x => (string)x["Names"]!));
            Assert.Equal(2, (int)Row(a)["Transfer"]!["Compare"]!);
            Assert.Equal(0, (int)Row(late)["Transfer"]!["Compare"]!);
            Assert.False((bool)c[0]["Confirmed"]!);
        }

        // ---- who may call what

        [Fact]
        public void New_routes_refuse_a_missing_token_and_the_wrong_role()
        {
            var mode = AuthContext.Mode;
            try
            {
                AuthContext.Mode = "Log";
                Visit a = Patient("Ali", 5000), b = Patient("Bilal", 5000);
                var proof = Took(1, "10000", a);
                Joined(proof, b);
                IActionResult[] DoctorRoutes(AuthIdentity? who) => new[]
                {
                    Call(who, c => c.Separate(proof, new PaymentProofController.SeparateDTO { ChildId = b.Child })),
                    Call(who, c => c.ConfirmTransfer(proof, new PaymentProofController.ConfirmTransferDTO())),
                    Call(who, c => c.Compare(proof)),
                };
                IActionResult JoinAs(AuthIdentity? who) => Call(who, c => c.Join(proof, new PaymentProofController.JoinDTO { ScheduleIds = new List<long> { b.Dose } }));
                Assert.All(DoctorRoutes(null).Append(JoinAs(null)), r => Assert.Equal(401, Code(r)));
                foreach (var who in new[] { Amir, new AuthIdentity { UserId = 5, Role = "MANAGER", DoctorId = w.DoctorId, ManagerId = 1 }, new AuthIdentity { UserId = 6, Role = "DOCTOR", DoctorId = w.DoctorId + 50 } })
                    Assert.All(DoctorRoutes(who), r => Assert.Equal(403, Code(r)));
                Assert.Equal(403, Code(JoinAs(Doctor)));
                Assert.False(IsConfirmed(a) || IsConfirmed(b));
                Assert.Equal(2, Row(a)["Transfer"]!["Patients"]!.Count());
            }
            finally { AuthContext.Mode = mode; }
        }

        // ---- direct sales keep one picture per bill

        [Fact]
        public void A_direct_sale_gets_the_amount_check_but_never_joins()
        {
            Change(db => db.DirectSales.Add(new DirectSale { DoctorId = w.DoctorId, ClinicId = w.ClinicA, BrandId = w.BrandId, SaleBillNo = "DS-1", ClientName = "Walk in", SaleDate = Day, Quantity = 1, SalePricePerUnit = 3000, TotalSaleValue = 3000, PaymentMode = "Online", PaymentCollectorPaId = amir }));
            var r = Json(Call(Amir, c => c.Upload(Photo(1), null, "DS-1", "2000").GetAwaiter().GetResult()));
            Ok(r);
            var proof = (string)r["ResponseData"]!["ProofId"]!;
            var sale = Json(Call(Doctor, c => c.Status()))["ResponseData"]!["Sales"]!.Single();
            Assert.Equal("Short", (string)sale["Transfer"]!["Verdict"]!);
            var again = Json(Call(Amir, c => c.Upload(Photo(1), null, "DS-1", "2000").GetAwaiter().GetResult()));
            Ok(again);
            Assert.Equal(proof, (string)again["ResponseData"]!["ProofId"]!);
            Refused(Json(Call(Amir, c => c.Upload(Photo(2), null, "DS-1", "2000").GetAwaiter().GetResult())), "already has a screenshot");
            var a = Patient("Ali", 5000);
            Refused(Join(Amir, proof, a), "covers no payment");
            Refused(Confirm(proof, 3000), "no patient payment");
            Assert.StartsWith("a direct sale", (string)Upload(Amir, 1, "5000", a)["ResponseData"]!["SamePictureAs"]!);
        }
    }
}
