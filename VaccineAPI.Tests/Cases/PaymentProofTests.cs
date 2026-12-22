using System;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using VaccineAPI;
using VaccineAPI.Controllers;
using VaccineAPI.Models;
using VaccineAPI.Services;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases
{
    // Online payment screenshots + daily match (ONLINE_PAYMENT_PROOF_SPEC.md).
    [Collection("AuthStatics")]
    public class PaymentProofTests
    {
        private sealed class Fx { public long PaId, PaUserId, OtherPaId, DoctorUserId, InvoiceId; }

        private static DefaultHttpContext AsCaller(AuthIdentity? id)
        {
            var ctx = new DefaultHttpContext();
            if (id != null) ctx.Items["auth.identity"] = id;
            AuthContext.Accessor = new HttpContextAccessor { HttpContext = ctx };
            return ctx;
        }

        private static AuthIdentity Pa(StockWorld w, Fx f) => new AuthIdentity { UserId = f.PaUserId, Role = "PA", DoctorId = w.DoctorId, PaId = f.PaId };
        private static AuthIdentity Doc(StockWorld w, Fx f) => new AuthIdentity { UserId = f.DoctorUserId, Role = "DOCTOR", DoctorId = w.DoctorId };

        private static readonly DateTime Start = new DateTime(2026, 12, 1);

        // Dose 1 given on `given`, paid Online, collected by the PA, on an unconfirmed invoice.
        private static Fx Seed(StockWorld w, DateTime given, bool start = true)
        {
            using var db = w.NewContext();
            db.BypassInventoryWriterCheck = true;
            long NewPa(string name)
            {
                var u = new User { MobileNumber = "35" + Guid.NewGuid().ToString("N")[..8], Password = "x", UserType = "PA", CountryCode = "92" };
                db.Users.Add(u); db.SaveChanges();
                var pa = new PersonalAssistant { Name = name, DoctorId = w.DoctorId, UserId = u.Id, IsActive = true };
                db.PersonalAssistant.Add(pa); db.SaveChanges();
                return pa.Id;
            }
            var paId = NewPa("Amir");
            var other = NewPa("Sapna");
            var inv = new InvoiceSubmission { ChildId = w.ChildId, DoctorId = w.DoctorId, PaId = paId, ClinicId = w.ClinicA, InvoiceDate = given, SubmittedAt = DateTime.UtcNow, TotalAmount = 12400, PaymentMode = "Online" };
            db.InvoiceSubmissions.Add(inv); db.SaveChanges();
            var s = db.Schedules.Single(x => x.Id == w.Schedule1Id);
            s.IsDone = true; s.GivenDate = given; s.IsPaymentCollected = true; s.PaymentMode = "Online"; s.Amount = 12400;
            s.PaymentCollectorPaId = paId; s.InvoiceSubmissionId = inv.Id;
            if (start) db.PaymentProofStarts.Add(new PaymentProofStart { DoctorId = w.DoctorId, StartDay = Start, SetAt = DateTime.UtcNow });
            db.SaveChanges();
            var duid = db.Doctors.Single(x => x.Id == w.DoctorId).UserId;
            return new Fx { PaId = paId, PaUserId = db.PersonalAssistant.Single(p => p.Id == paId).UserId, OtherPaId = other, DoctorUserId = duid, InvoiceId = inv.Id };
        }

        private static IFormFile Jpeg(byte tag = 1)
        {
            var b = new byte[2000];
            b[0] = 0xFF; b[1] = 0xD8; b[2] = 0xFF; b[3] = 0xE0; b[100] = tag;
            return new FormFile(new MemoryStream(b), 0, b.Length, "image", "p.jpg");
        }

        private static (bool ok, string msg, dynamic? data) Read(IActionResult r)
        {
            var v = (r as ObjectResult)!.Value!;
            var t = v.GetType();
            bool ok = (bool)t.GetProperty("IsSuccess")!.GetValue(v)!;
            string msg = (string?)t.GetProperty("Message")?.GetValue(v) ?? "";
            return (ok, msg, t.GetProperty("ResponseData")?.GetValue(v));
        }

        private static IActionResult Upload(StockWorld w, AuthIdentity? id, IFormFile img, string ids)
        {
            using var db = w.NewContext();
            var c = new PaymentProofController(db) { ControllerContext = new ControllerContext { HttpContext = AsCaller(id) } };
            return c.Upload(img, ids, null).GetAwaiter().GetResult();
        }

        [Fact]
        public void Every_new_route_refuses_a_request_without_a_token_even_in_log_mode()
        {
            var mode = AuthContext.Mode;
            try
            {
                AuthContext.Mode = "Log";
                using var w = new StockWorld();
                Seed(w, Start);
                using var db = w.NewContext();
                var ctx = AsCaller(null);
                var p = new PaymentProofController(db) { ControllerContext = new ControllerContext { HttpContext = ctx } };
                var m = new OnlineMatchController(db) { ControllerContext = new ControllerContext { HttpContext = ctx } };
                Assert.Equal(401, ((ObjectResult)p.Upload(Jpeg(), w.Schedule1Id.ToString(), null).GetAwaiter().GetResult()).StatusCode);
                Assert.Equal(401, ((ObjectResult)p.Image("x")).StatusCode);
                Assert.Equal(401, ((ObjectResult)p.Mine()).StatusCode);
                Assert.Equal(401, ((ObjectResult)p.Status()).StatusCode);
                Assert.Equal(401, ((ObjectResult)m.Get()).StatusCode);
                Assert.Equal(401, ((ObjectResult)m.Post(new OnlineMatchController.MatchDTO { Day = "2026-12-01", BankAmount = 1 })).StatusCode);
            }
            finally { AuthContext.Mode = mode; }
        }

        [Fact]
        public void Collector_uploads_and_the_doctor_sees_screenshot_status()
        {
            using var w = new StockWorld();
            var f = Seed(w, Start);
            var r = Read(Upload(w, Pa(w, f), Jpeg(), w.Schedule1Id.ToString()));
            Assert.True(r.ok, r.msg);

            using var db = w.NewContext();
            AsCaller(Doc(w, f));
            var (inv, _) = PaymentProofService.StatusesForDoctor(db, w.DoctorId);
            Assert.Equal("Screenshot", inv[f.InvoiceId].ProofStatus);
            Assert.Equal(1, db.PaymentProofImages.Count());
        }

        [Fact]
        public void Payments_before_the_start_day_get_no_status_and_take_no_picture()
        {
            using var w = new StockWorld();
            var f = Seed(w, Start.AddDays(-1));
            var r = Read(Upload(w, Pa(w, f), Jpeg(), w.Schedule1Id.ToString()));
            Assert.False(r.ok);
            using var db = w.NewContext();
            Assert.Empty(PaymentProofService.StatusesForDoctor(db, w.DoctorId).invoices);
            Assert.Empty(PaymentProofService.ForPa(db, w.DoctorId, f.PaId));
        }

        [Fact]
        public void No_start_row_means_the_feature_is_off()
        {
            using var w = new StockWorld();
            var f = Seed(w, Start, start: false);
            Assert.False(Read(Upload(w, Pa(w, f), Jpeg(), w.Schedule1Id.ToString())).ok);
            using var db = w.NewContext();
            Assert.Empty(PaymentProofService.StatusesForDoctor(db, w.DoctorId).invoices);
        }

        [Fact]
        public void Another_PA_or_a_doctor_cannot_upload()
        {
            using var w = new StockWorld();
            var f = Seed(w, Start);
            var other = new AuthIdentity { UserId = 999, Role = "PA", DoctorId = w.DoctorId, PaId = f.OtherPaId };
            Assert.False(Read(Upload(w, other, Jpeg(), w.Schedule1Id.ToString())).ok);
            Assert.Equal(403, ((ObjectResult)Upload(w, Doc(w, f), Jpeg(), w.Schedule1Id.ToString())).StatusCode);
        }

        [Fact]
        public void No_upload_after_the_doctor_confirmed()
        {
            using var w = new StockWorld();
            var f = Seed(w, Start);
            using (var db = w.NewContext()) { db.InvoiceSubmissions.Single(i => i.Id == f.InvoiceId).IsConfirmedByDoctor = true; db.SaveChanges(); }
            var r = Read(Upload(w, Pa(w, f), Jpeg(), w.Schedule1Id.ToString()));
            Assert.False(r.ok);
            Assert.Contains("already confirmed", r.msg);
        }

        [Fact]
        public void Not_a_picture_is_refused_and_a_second_different_picture_is_refused()
        {
            using var w = new StockWorld();
            var f = Seed(w, Start);
            var txt = new byte[2000];
            Assert.False(Read(Upload(w, Pa(w, f), new FormFile(new MemoryStream(txt), 0, txt.Length, "image", "a.txt"), w.Schedule1Id.ToString())).ok);
            Assert.True(Read(Upload(w, Pa(w, f), Jpeg(1), w.Schedule1Id.ToString())).ok);
            Assert.True(Read(Upload(w, Pa(w, f), Jpeg(1), w.Schedule1Id.ToString())).ok);   // same picture again: returns the existing one
            Assert.False(Read(Upload(w, Pa(w, f), Jpeg(2), w.Schedule1Id.ToString())).ok);
            using var db = w.NewContext();
            Assert.Equal(1, db.PaymentProofs.Count());
        }

        private static IActionResult AskNew(StockWorld w, AuthIdentity? id, string proofId, string? note = null)
        {
            using var db = w.NewContext();
            var c = new PaymentProofController(db) { ControllerContext = new ControllerContext { HttpContext = AsCaller(id) } };
            return c.NewPhoto(proofId, new PaymentProofController.NewPhotoDTO { Note = note });
        }

        [Fact]
        public void Doctor_rejects_a_screenshot_the_PA_must_send_a_different_one()
        {
            using var w = new StockWorld();
            var f = Seed(w, Start);
            Assert.True(Read(Upload(w, Pa(w, f), Jpeg(1), w.Schedule1Id.ToString())).ok);
            string proofId;
            using (var db = w.NewContext()) proofId = db.PaymentProofs.Single().Id;

            // only the owning doctor; a PA gets 403, no token 401
            Assert.Equal(403, ((ObjectResult)AskNew(w, Pa(w, f), proofId)).StatusCode);
            Assert.Equal(401, ((ObjectResult)AskNew(w, null, proofId)).StatusCode);
            var other = new AuthIdentity { UserId = 777, Role = "DOCTOR", DoctorId = w.DoctorId + 1000 };
            Assert.Equal(403, ((ObjectResult)AskNew(w, other, proofId)).StatusCode);

            var r = Read(AskNew(w, Doc(w, f), proofId, "Amount does not show"));
            Assert.True(r.ok, r.msg);
            Assert.False(Read(AskNew(w, Doc(w, f), proofId)).ok);   // already asked

            using (var db = w.NewContext())
            {
                var st = PaymentProofService.StatusesForDoctor(db, w.DoctorId).invoices[f.InvoiceId];
                Assert.Equal("NewPhotoAsked", st.ProofStatus);
                Assert.Equal("Amount does not show", st.NewPhotoNote);
                var item = PaymentProofService.ForPa(db, w.DoctorId, f.PaId).Single();
                Assert.False(item.HasPhoto);
                Assert.True(item.NewPhotoAsked);
                Assert.Equal("Amount does not show", item.NewPhotoNote);
                Assert.False(db.InvoiceSubmissions.Single(i => i.Id == f.InvoiceId).IsConfirmedByDoctor);   // payment unchanged
            }

            // the same picture again is refused; a different one replaces it
            Assert.False(Read(Upload(w, Pa(w, f), Jpeg(1), w.Schedule1Id.ToString())).ok);
            Assert.True(Read(Upload(w, Pa(w, f), Jpeg(2), w.Schedule1Id.ToString())).ok);
            using (var db = w.NewContext())
            {
                Assert.Equal("Screenshot", PaymentProofService.StatusesForDoctor(db, w.DoctorId).invoices[f.InvoiceId].ProofStatus);
                Assert.True(PaymentProofService.ForPa(db, w.DoctorId, f.PaId).Single().HasPhoto);
            }
        }

        [Fact]
        public void No_new_photo_request_after_the_doctor_confirmed()
        {
            using var w = new StockWorld();
            var f = Seed(w, Start);
            Assert.True(Read(Upload(w, Pa(w, f), Jpeg(1), w.Schedule1Id.ToString())).ok);
            string proofId;
            using (var db = w.NewContext())
            {
                proofId = db.PaymentProofs.Single().Id;
                db.InvoiceSubmissions.Single(i => i.Id == f.InvoiceId).IsConfirmedByDoctor = true; db.SaveChanges();
            }
            var r = Read(AskNew(w, Doc(w, f), proofId));
            Assert.False(r.ok);
            Assert.Contains("already confirmed", r.msg);
        }

        [Fact]
        public void Only_the_owning_doctor_and_the_uploader_see_the_picture_managers_never()
        {
            using var w = new StockWorld();
            var f = Seed(w, Start);
            Upload(w, Pa(w, f), Jpeg(), w.Schedule1Id.ToString());
            using var db = w.NewContext();
            var id = db.PaymentProofs.Single().Id;
            IActionResult Get(AuthIdentity who) => new PaymentProofController(db) { ControllerContext = new ControllerContext { HttpContext = AsCaller(who) } }.Image(id);
            Assert.IsType<FileContentResult>(Get(Doc(w, f)));
            Assert.IsType<FileContentResult>(Get(Pa(w, f)));
            Assert.Equal(403, ((ObjectResult)Get(new AuthIdentity { UserId = 5, Role = "MANAGER", DoctorId = w.DoctorId, ManagerId = 1 })).StatusCode);
            Assert.Equal(403, ((ObjectResult)Get(new AuthIdentity { UserId = 6, Role = "DOCTOR", DoctorId = w.DoctorId + 50 })).StatusCode);
            Assert.Equal(403, ((ObjectResult)Get(new AuthIdentity { UserId = 7, Role = "PA", DoctorId = w.DoctorId, PaId = f.OtherPaId })).StatusCode);
        }

        [Fact]
        public void Cleanup_deletes_the_bytes_after_7_days_and_keeps_the_fingerprint()
        {
            using var w = new StockWorld();
            var f = Seed(w, Start);
            Upload(w, Pa(w, f), Jpeg(), w.Schedule1Id.ToString());
            using (var db = w.NewContext()) Assert.Equal(0, PaymentProofCleanupService.RunOnce(db, DateTime.UtcNow.AddDays(6)));
            using (var db = w.NewContext()) Assert.Equal(1, PaymentProofCleanupService.RunOnce(db, DateTime.UtcNow.AddDays(8)));
            using (var db = w.NewContext())
            {
                Assert.Equal(0, db.PaymentProofImages.Count());
                var p = db.PaymentProofs.Single();
                Assert.NotNull(p.DeletedAt);
                Assert.Equal(64, p.Sha256.Length);
                Assert.Equal("Deleted", PaymentProofService.StatusesForDoctor(db, w.DoctorId).invoices[f.InvoiceId].ProofStatus);
            }
            using (var db = w.NewContext()) Assert.Equal(0, PaymentProofCleanupService.RunOnce(db, DateTime.UtcNow.AddDays(9)));
        }

        [Fact]
        public void Daily_match_needs_a_reason_when_different_and_is_final()
        {
            using var w = new StockWorld();
            var f = Seed(w, Start);
            using var db = w.NewContext();
            var c = new OnlineMatchController(db) { ControllerContext = new ControllerContext { HttpContext = AsCaller(Doc(w, f)) } };
            string day = Start.ToString("yyyy-MM-dd");
            Assert.False(Read(c.Post(new OnlineMatchController.MatchDTO { Day = day, BankAmount = 12000 })).ok);
            Assert.False(Read(c.Post(new OnlineMatchController.MatchDTO { Day = Start.AddDays(-1).ToString("yyyy-MM-dd"), BankAmount = 0 })).ok);
            var ok = Read(c.Post(new OnlineMatchController.MatchDTO { Day = day, BankAmount = 12000, Reason = "Rs 400 came next day" }));
            Assert.True(ok.ok, ok.msg);
            Assert.False(Read(c.Post(new OnlineMatchController.MatchDTO { Day = day, BankAmount = 12400 })).ok);
            var m = db.OnlineMatches.Single();
            Assert.Equal(12400m, m.RecordedTotal);
            Assert.Equal(-400m, m.Difference);
        }

        [Fact]
        public void A_PA_cannot_open_the_daily_match()
        {
            using var w = new StockWorld();
            var f = Seed(w, Start);
            using var db = w.NewContext();
            var c = new OnlineMatchController(db) { ControllerContext = new ControllerContext { HttpContext = AsCaller(Pa(w, f)) } };
            Assert.Equal(403, ((ObjectResult)c.Get()).StatusCode);
        }
            [Fact]
        public void Payment_mode_cannot_change_after_the_doctor_confirmed()
        {
            using var w = new StockWorld();
            var f = Seed(w, Start);
            using (var db = w.NewContext()) { db.InvoiceSubmissions.Single(i => i.Id == f.InvoiceId).IsConfirmedByDoctor = true; db.SaveChanges(); }
            using (var db = w.NewContext())
            {
                AsCaller(Pa(w, f));
                var r = w.Schedules(db).RecordPaymentMode(w.Schedule1Id, new VaccineAPI.ModelDTO.ScheduleDTO { PaymentMode = "Cash", CallerUserId = f.PaUserId });
                var resp = (Response<VaccineAPI.ModelDTO.ScheduleDTO>)((ObjectResult)r).Value!;
                Assert.False(resp.IsSuccess);
            }
            using (var db = w.NewContext()) Assert.Equal("Online", db.Schedules.Single(s => s.Id == w.Schedule1Id).PaymentMode);
        }
            [Fact]
        public void A_start_day_in_the_future_keeps_everything_off()
        {
            using var w = new StockWorld();
            var f = Seed(w, Start, start: false);
            using (var db = w.NewContext()) { db.PaymentProofStarts.Add(new PaymentProofStart { DoctorId = w.DoctorId, StartDay = Pkt.Today().AddDays(1), SetAt = DateTime.UtcNow }); db.SaveChanges(); }
            using (var db = w.NewContext()) Assert.Null(PaymentProofService.StartDay(db, w.DoctorId));
            Assert.False(Read(Upload(w, Pa(w, f), Jpeg(), w.Schedule1Id.ToString())).ok);
        }

        // PA photo list: a visit's amount is the invoice total (visit fee included), counted once per
        // invoice; a dose with no invoice adds its own price.
        [Fact]
        public void VisitAmount_UsesInvoiceTotal_IncludingVisitFee()
        {
            var totals = new System.Collections.Generic.Dictionary<long, decimal> { [10] = 2804m };
            var doses = new[]
            {
                new Schedule { Id = 1, InvoiceSubmissionId = 10, Amount = 1304m },
                new Schedule { Id = 2, InvoiceSubmissionId = 10, Amount = 0m },
                new Schedule { Id = 3, InvoiceSubmissionId = null, Amount = 500m },
            };
            Assert.Equal(3304m, PaymentProofService.VisitAmount(doses, totals));
            Assert.Equal(1800m, PaymentProofService.VisitAmount(
                new[] { new Schedule { Id = 4, InvoiceSubmissionId = 11, Amount = 0m } },
                new System.Collections.Generic.Dictionary<long, decimal> { [11] = 1800m }));
        }
    }
}
