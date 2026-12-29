using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using VaccineAPI.Models;
using VaccineAPI.Services;

namespace VaccineAPI.Controllers
{
    // Online payment screenshots. Spec: ONLINE_PAYMENT_PROOF_SPEC.md section 6.2. One picture for several patients paid in
    // one transfer: ONE_RECEIPT_SEVERAL_PATIENTS_SPEC.md section 6.
    // Every route refuses a request without a login token, whatever Auth:Mode says (prod runs Log).
    // Doctor and PA come from the token, never from the body or query.
    [Route("api/[controller]")]
    [ApiController]
    public class PaymentProofController : ControllerBase
    {
        private readonly Context _db;
        public PaymentProofController(Context db) { _db = db; }

        private static IActionResult NoToken() => new ObjectResult(new { IsSuccess = false, Unauthorized = true, Message = "Session expired. Please sign in again." }) { StatusCode = 401 };
        private static IActionResult Denied() => new ObjectResult(new { IsSuccess = false, Message = "You do not have access to this." }) { StatusCode = 403 };
        private static IActionResult Fail(string m) => new OkObjectResult(new { IsSuccess = false, Message = m });

        // POST /api/PaymentProof   multipart: image + (scheduleIds = "1,2,3" | saleBillNo) + receiptAmount
        // scheduleIds: one visit, or the visits of several patients on the same day paid in one transfer.
        [HttpPost]
        [RequestSizeLimit(400_000)]
        [RequestFormLimits(MultipartBodyLengthLimit = 400_000)]
        public async Task<IActionResult> Upload([FromForm] IFormFile? image, [FromForm] string? scheduleIds, [FromForm] string? saleBillNo,
            [FromForm] string? receiptAmount = null)
        {
            var id = AuthContext.Current;
            if (id == null) return NoToken();
            if (id.Role != "PA" || !id.PaId.HasValue || !id.DoctorId.HasValue) return Denied();
            long doctorId = id.DoctorId.Value, paId = id.PaId.Value;

            var start = PaymentProofService.StartDay(_db, doctorId);
            if (!start.HasValue) return Fail("Payment screenshots are not switched on yet.");

            if (image == null || image.Length <= 0) return Fail("No picture received.");
            if (image.Length > PaymentProofService.MaxBytes) return Fail("Picture is too large. Please try again.");
            byte[] bytes;
            using (var ms = new MemoryStream()) { await image.CopyToAsync(ms); bytes = ms.ToArray(); }
            var mime = PaymentProofService.SniffMime(bytes);
            if (mime == null) return Fail("Only JPEG, PNG or WebP pictures.");

            // Not sent = an app version from before the amount box: accepted, shown to the doctor as "Amount not typed".
            decimal? receipt = null;
            if (!string.IsNullOrWhiteSpace(receiptAmount))
            {
                if (!decimal.TryParse(receiptAmount.Replace(",", "").Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var typed)
                    || Math.Round(typed, 2) <= 0 || typed > PaymentProofService.MaxReceipt)
                    return Fail("Type the amount shown on the receipt.");
                receipt = Math.Round(typed, 2);
            }

            var doseIds = new List<long>();
            if (!string.IsNullOrWhiteSpace(scheduleIds))
            {
                foreach (var part in scheduleIds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    if (long.TryParse(part, out var x)) doseIds.Add(x);
                doseIds = doseIds.Distinct().ToList();
                if (doseIds.Count == 0 || doseIds.Count > MaxDoses) return Fail("No payment chosen.");
            }
            else if (string.IsNullOrWhiteSpace(saleBillNo)) return Fail("No payment chosen.");

            lock (PaymentProofService.LockFor(doctorId))
                return Store(doctorId, paId, start.Value, bytes, mime, receipt, doseIds, saleBillNo);
        }

        private const int MaxDoses = 100;

        // The PA's own Online doses among these, or why they take no picture. Doses the doctor gave (no PA collector) are skipped.
        private (List<Schedule> doses, string? refusal) OwnDoses(long doctorId, long paId, DateTime start, List<long> doseIds)
        {
            var online = PaymentProofService.OnlineDoses(_db, doctorId, start).Where(s => doseIds.Contains(s.Id)).ToList();
            if (online.Count == 0) return (online, "This payment is not an Online payment from the start day, so it takes no screenshot.");
            var doses = online.Where(s => s.PaymentCollectorPaId == paId).OrderBy(s => s.Id).ToList();
            if (doses.Count == 0) return (doses, "Only the PA who collected this payment can add its screenshot.");
            if (doses.Select(s => s.ChildId).Distinct().Count() > 1 && doses.Select(s => s.GivenDate!.Value.Date).Distinct().Count() > 1)
                return (doses, "One screenshot covers patients of the same day only.");
            if (PaymentProofService.AnyDoseConfirmed(_db, doses)) return (doses, "The doctor already confirmed this payment.");
            return (doses, null);
        }

        // Runs inside the doctor's lock.
        private IActionResult Store(long doctorId, long paId, DateTime start, byte[] bytes, string mime, decimal? receipt, List<long> doseIds, string? saleBillNo)
        {
            var sha = PaymentProofService.Sha256Hex(bytes);
            using var tx = _db.Database.BeginTransaction();

            var doses = new List<Schedule>();
            var linkSaleIds = new List<long>();
            if (doseIds.Count > 0)
            {
                string? refusal;
                (doses, refusal) = OwnDoses(doctorId, paId, start, doseIds);
                if (refusal != null) return Fail(refusal);
            }
            else
            {
                var saleRows = PaymentProofService.OnlineSales(_db, doctorId, start).Where(d => d.SaleBillNo == saleBillNo).ToList();
                if (saleRows.Count == 0) return Fail("This sale is not an Online payment from the start day, so it takes no screenshot.");
                if (saleRows.Any(d => d.PaymentCollectorPaId != paId)) return Fail("Only the PA who collected this payment can add its screenshot.");
                if (saleRows.Any(d => d.IsConfirmedByDoctor)) return Fail("The doctor already confirmed this payment.");
                linkSaleIds = saleRows.Select(d => d.Id).ToList();
            }
            var linkScheduleIds = doses.Select(s => s.Id).ToList();
            var children = doses.Select(s => s.ChildId).Distinct().ToList();

            // One current picture per payment (rule 3). The same picture again returns the existing one.
            var byPayment = linkScheduleIds.Count > 0 ? PaymentProofService.CurrentBy(_db, linkScheduleIds, false) : PaymentProofService.CurrentBy(_db, linkSaleIds, true);
            var currents = byPayment.Values.GroupBy(p => p.Id).Select(g => g.First()).ToList();
            if (currents.Any(p => p.NewPhotoAt.HasValue && p.Sha256 == sha))
                return Fail("The doctor asked for a new photo. Please send a different picture.");
            var again = currents.FirstOrDefault(p => p.Sha256 == sha && p.PaId == paId);
            if (again != null && (linkSaleIds.Count > 0 || linkScheduleIds.All(x => byPayment.TryGetValue(x, out var c) && c.Id == again.Id)))
                return Ok(new { IsSuccess = true, Message = "Screenshot already added.", ResponseData = Added(doctorId, again, null, null) });
            if (currents.Any(p => p.Id != again?.Id && !p.NewPhotoAt.HasValue && !p.DeletedAt.HasValue))
                return Fail("This payment already has a screenshot.");
            ReleaseOld(currents.Where(p => p.Id != again?.Id), children);

            // The same file already covers another payment of this PA and day: one transfer, no second copy (T7).
            var first = linkScheduleIds.Count > 0 ? SameFileTransfer(doctorId, paId, sha, doses) : null;
            if (first != null)
            {
                var kept = _db.PaymentProofs.Single(p => p.Id == first.Proof.Id);
                if (!kept.ReceiptAmount.HasValue) kept.ReceiptAmount = receipt;
                AddPatients(kept, first, doses, "same file");
                _db.SaveChanges();
                tx.Commit();
                return Ok(new { IsSuccess = true, Message = "Screenshot added", ResponseData = Added(doctorId, kept,
                    receipt.HasValue ? null : AlsoOn(first, first.Parts), first.Names) });   // an app without the amount box shows its usual warning
            }

            var now = DateTime.UtcNow;
            var proof = new PaymentProof
            {
                Id = Guid.NewGuid().ToString(),
                DoctorId = doctorId, PaId = paId, ChildId = children.Count > 0 ? children[0] : (long?)null,
                Mime = mime, SizeBytes = bytes.Length, Sha256 = sha, ReceiptAmount = receipt,
                ClientVersion = Trunc(Request.Headers["X-Client-Version"].ToString(), 30),
                CreatedAt = now, DeleteAfter = now.AddDays(PaymentProofService.KeepDays),
            };
            _db.PaymentProofs.Add(proof);
            _db.PaymentProofImages.Add(new PaymentProofImage { ProofId = proof.Id, Bytes = bytes });
            foreach (var s in linkScheduleIds) _db.PaymentProofLinks.Add(new PaymentProofLink { ProofId = proof.Id, ScheduleId = s });
            foreach (var d in linkSaleIds) _db.PaymentProofLinks.Add(new PaymentProofLink { ProofId = proof.Id, DirectSaleId = d });
            _db.SaveChanges();
            tx.Commit();

            // Warning only (D4): the same picture on another child's payment.
            return Ok(new { IsSuccess = true, Message = "Screenshot added", ResponseData = Added(doctorId, proof, PaymentProofService.SameAs(_db, proof), null) });
        }

        private void ReleaseOld(IEnumerable<PaymentProof> old, List<long> children)
        {
            foreach (var pid in old.Select(p => p.Id).ToList())
                PaymentProofService.Release(_db, _db.PaymentProofs.Single(p => p.Id == pid), children);
        }

        // An open transfer of this PA and day with exactly this file, unless the doctor took one of these patients off it.
        private PaymentProofService.Transfer? SameFileTransfer(long doctorId, long paId, string sha, List<Schedule> doses)
        {
            var days = doses.Select(s => s.GivenDate!.Value.Date).Distinct().ToList();
            if (days.Count != 1) return null;
            var ids = doses.Select(s => s.Id).ToList();
            var same = _db.PaymentProofs.AsNoTracking().Where(p => p.DoctorId == doctorId && p.PaId == paId && p.Sha256 == sha
                && p.UnlinkedAt == null && p.DeletedAt == null && p.NewPhotoAt == null).OrderBy(p => p.CreatedAt).Select(p => p.Id).ToList();
            foreach (var pid in same)
            {
                var t = PaymentProofService.VisitTransferOf(_db, doctorId, pid);
                if (t != null && !t.AnyConfirmed && t.Days.Contains(days[0]) && !PaymentProofService.WasSeparated(_db, pid, ids)) return t;
            }
            return null;
        }

        private void AddPatients(PaymentProof p, PaymentProofService.Transfer t, List<Schedule> doses, string how)
        {
            var have = _db.PaymentProofLinks.Where(l => l.ProofId == p.Id && l.SeparatedAt == null && l.ScheduleId.HasValue).Select(l => l.ScheduleId!.Value).ToList();
            foreach (var s in doses.Where(s => !have.Contains(s.Id))) _db.PaymentProofLinks.Add(new PaymentProofLink { ProofId = p.Id, ScheduleId = s.Id });
            foreach (var c in doses.Where(s => !have.Contains(s.Id)).GroupBy(s => s.ChildId))
                FinancialAudit.Stamp(_db, "PaymentProofJoined", doctorId: p.DoctorId, childId: c.Key,
                    detail: new { proofId = p.Id, paId = p.PaId, how, scheduleIds = c.Select(s => s.Id), with = t.Parts.Where(x => x.ChildId != c.Key).Select(x => x.ChildId) });
        }

        // What the PA's app shows after a picture or "Same transfer". Older apps read ProofId and SamePictureAs only.
        private object Added(long doctorId, PaymentProof p, string? samePictureAs, string? joinedWith)
        {
            var t = PaymentProofService.VisitTransferOf(_db, doctorId, p.Id);
            return new
            {
                ProofId = p.Id, SamePictureAs = samePictureAs, JoinedWith = joinedWith, p.ReceiptAmount,
                Names = t?.Names, Patients = t?.Parts.Count ?? 1, Total = t?.Total, t?.Verdict, t?.Difference, Left = Left(t),
            };
        }

        private static decimal? Left(PaymentProofService.Transfer? t) => t?.Difference == null ? (decimal?)null : Math.Max(0, t.Difference.Value);

        public class JoinDTO { public List<long>? ScheduleIds { get; set; } }

        // POST /api/PaymentProof/{id}/join  {ScheduleIds}: the PA says this payment is the same transfer as the picture
        // they already took today. No second photo (T1).
        [HttpPost("{proofId}/join")]
        public IActionResult Join(string proofId, [FromBody] JoinDTO? dto)
        {
            var id = AuthContext.Current;
            if (id == null) return NoToken();
            if (id.Role != "PA" || !id.PaId.HasValue || !id.DoctorId.HasValue) return Denied();
            long doctorId = id.DoctorId.Value, paId = id.PaId.Value;
            var doseIds = (dto?.ScheduleIds ?? new List<long>()).Distinct().ToList();
            if (doseIds.Count == 0 || doseIds.Count > MaxDoses) return Fail("No payment chosen.");
            var start = PaymentProofService.StartDay(_db, doctorId);
            if (!start.HasValue) return Fail("Payment screenshots are not switched on yet.");

            lock (PaymentProofService.LockFor(doctorId))
            {
                using var tx = _db.Database.BeginTransaction();
                var p = _db.PaymentProofs.FirstOrDefault(x => x.Id == proofId);
                if (p == null) return NotFound(new { IsSuccess = false, Message = "Picture not found." });
                if (p.DoctorId != doctorId || p.PaId != paId) return Denied();
                if (p.DeletedAt.HasValue || p.NewPhotoAt.HasValue) return Fail("That transfer has no usable screenshot any more. Please take a photo.");
                var t = PaymentProofService.VisitTransferOf(_db, doctorId, p.Id);
                if (t == null) return Fail("That transfer covers no payment any more. Please take a photo.");

                var (doses, refusal) = OwnDoses(doctorId, paId, start.Value, doseIds);
                if (refusal != null) return Fail(refusal);
                var ids = doses.Select(s => s.Id).ToList();
                var byDose = PaymentProofService.CurrentBy(_db, ids, false);
                // A second tap, or a retry after the answer was lost.
                if (ids.All(x => byDose.TryGetValue(x, out var c) && c.Id == p.Id))
                    return Ok(new { IsSuccess = true, Message = "Already on this transfer.", ResponseData = Added(doctorId, p, null, OthersOn(t, doses)) });

                if (t.AnyConfirmed) return Fail("The doctor already confirmed that transfer. Please take a photo.");
                if (doses.Any(s => !t.Days.Contains(s.GivenDate!.Value.Date))) return Fail("That transfer is from another day. Please take a photo.");
                if (PaymentProofService.WasSeparated(_db, p.Id, ids)) return Fail("The doctor separated this patient from that transfer. Please take a photo of this payment's receipt.");
                var old = byDose.Values.Where(x => x.Id != p.Id).GroupBy(x => x.Id).Select(g => g.First()).ToList();
                if (old.Any(x => !x.NewPhotoAt.HasValue && !x.DeletedAt.HasValue)) return Fail("This payment already has a screenshot.");

                ReleaseOld(old, doses.Select(s => s.ChildId).Distinct().ToList());
                AddPatients(p, t, doses, "same transfer");
                _db.SaveChanges();
                tx.Commit();
                return Ok(new { IsSuccess = true, Message = "Added to the transfer.", ResponseData = Added(doctorId, p, null, OthersOn(t, doses)) });
            }
        }

        private static string OthersOn(PaymentProofService.Transfer t, List<Schedule> doses)
        {
            var others = t.Parts.Where(x => !doses.Any(s => s.ChildId == x.ChildId)).ToList();
            return others.Count == 0 ? t.Names : others[0].Name + (others.Count > 1 ? " + " + (others.Count - 1) + " more" : "");
        }

        // The doctor's own picture for the three doctor routes below, or the answer to send instead.
        private (PaymentProof? p, IActionResult? refusal) OwnPicture(string proofId)
        {
            var id = AuthContext.Current;
            if (id == null) return (null, NoToken());
            if (id.Role != "DOCTOR" || !id.DoctorId.HasValue) return (null, Denied());
            var p = _db.PaymentProofs.FirstOrDefault(x => x.Id == proofId);
            if (p == null) return (null, NotFound(new { IsSuccess = false, Message = "Picture not found." }));
            return p.DoctorId == id.DoctorId.Value ? (p, null) : (null, Denied());
        }

        private static long LockKey() => AuthContext.Current?.DoctorId ?? 0;

        public class SeparateDTO { public long ChildId { get; set; } }

        // PATCH /api/PaymentProof/{id}/separate  {ChildId}: this patient was not part of the transfer (T8). The patient
        // needs a photo again. No money moves.
        [HttpPatch("{proofId}/separate")]
        public IActionResult Separate(string proofId, [FromBody] SeparateDTO? dto)
        {
            lock (PaymentProofService.LockFor(LockKey()))
            {
                var (p, no) = OwnPicture(proofId);
                if (p == null) return no!;
                var t = PaymentProofService.VisitTransferOf(_db, p.DoctorId, p.Id);
                var part = t?.Parts.FirstOrDefault(x => x.ChildId == dto?.ChildId);
                if (t == null || part == null) return Fail("This patient is not on this screenshot any more. Refresh the page.");
                if (t.Parts.Count < 2) return Fail("This screenshot covers one patient only. Ask for a new photo instead.");
                if (part.Confirmed || _db.InvoiceSubmissions.Any(i => part.InvoiceIds.Contains(i.Id) && i.IsConfirmedByDoctor))
                    return Fail("This payment is already confirmed.");
                PaymentProofService.Separate(_db, p, part.ChildId!.Value, t.Parts.First(x => x.ChildId != part.ChildId).ChildId!.Value);
                FinancialAudit.Stamp(_db, "PaymentProofSeparated", doctorId: p.DoctorId, childId: part.ChildId, amount: part.Amount,
                    detail: new { proofId = p.Id, paId = p.PaId, stays = t.Parts.Where(x => x.ChildId != part.ChildId).Select(x => x.ChildId) });
                _db.SaveChanges();
                return Ok(new { IsSuccess = true, Message = part.Name + " separated. The PA is asked for a photo. Payment unchanged." });
            }
        }

        public class ConfirmTransferDTO { public decimal? BankAmount { get; set; } }

        // PATCH /api/PaymentProof/{id}/confirm  {BankAmount}: one transfer, one Confirm (T5). Every open invoice of every
        // patient on the picture, or none. Same checks as Schedule/confirm-invoice.
        [HttpPatch("{proofId}/confirm")]
        public IActionResult ConfirmTransfer(string proofId, [FromBody] ConfirmTransferDTO? dto)
        {
            lock (PaymentProofService.LockFor(LockKey()))
            {
                var (p, no) = OwnPicture(proofId);
                if (p == null) return no!;
                if (dto?.BankAmount < 0 || dto?.BankAmount > PaymentProofService.MaxReceipt) return Fail("Type the amount you see in the bank app.");
                var t = PaymentProofService.VisitTransferOf(_db, p.DoctorId, p.Id);
                if (t == null) return Fail("This screenshot covers no patient payment to confirm here. Refresh the page.");

                var ids = t.Parts.SelectMany(x => x.InvoiceIds).Distinct().ToList();
                var all = _db.InvoiceSubmissions.Where(i => ids.Contains(i.Id)).ToList();
                var open = all.Where(i => !i.IsConfirmedByDoctor).OrderBy(i => i.Id).ToList();
                if (open.Count == 0 && !t.Parts.Any(x => x.MissingInvoice)) return Fail("This transfer is already confirmed.");
                foreach (var part in t.Parts)
                {
                    if (part.MissingInvoice) return Fail(part.Name + ": no invoice yet. Issue the invoice first, then confirm. Nothing was confirmed.");
                    foreach (var i in open.Where(i => part.InvoiceIds.Contains(i.Id)))
                    {
                        var why = InvoiceConfirm.Refusal(_db, i);
                        if (why != null) return Fail(part.Name + ": " + why + " Nothing was confirmed.");
                    }
                }

                // The doctor types what came for the whole transfer; what earlier confirmed invoices already took is not shared again.
                Dictionary<long, decimal>? share = null;
                if (dto?.BankAmount != null)
                    share = PaymentProofService.ShareBankAmount(open.Select(i => (i.Id, i.TotalAmount)),
                        Math.Max(0, Math.Round(dto.BankAmount.Value, 2) - all.Where(i => i.IsConfirmedByDoctor).Sum(i => i.BankAmount ?? i.TotalAmount)));
                using var tx = _db.Database.BeginTransaction();
                foreach (var i in open)
                {
                    InvoiceConfirm.Apply(_db, i, p.DoctorId, AuthContext.Current!.UserId, share != null ? share[i.Id] : (decimal?)null);
                    _db.SaveChanges();   // an assignment closes when its other invoices are confirmed: the next one must see this one
                }
                tx.Commit();
                return Ok(new { IsSuccess = true, Message = open.Count == 1 ? "Invoice confirmed." : open.Count + " invoices confirmed.",
                                ResponseData = new { InvoiceSubmissionIds = open.Select(i => i.Id).ToList() } });
            }
        }

        // GET /api/PaymentProof/{id}/compare  : other pictures by the same PA, same day, same amount (T6). The doctor looks;
        // nothing is decided here.
        [HttpGet("{proofId}/compare")]
        public IActionResult Compare(string proofId)
        {
            var (p, no) = OwnPicture(proofId);
            if (p == null) return no!;
            Response.Headers["Cache-Control"] = "no-store";
            return Ok(new
            {
                IsSuccess = true,
                ResponseData = PaymentProofService.CompareWith(_db, p.DoctorId, p.Id).Select(t => new
                {
                    ProofId = t.Proof.Id, t.Names, Patients = PatientList(t), Amount = t.Total, t.Proof.ReceiptAmount,
                    Time = Pkt.Format(t.Proof.CreatedAt, "dd MMM, h:mm tt"), Confirmed = t.Parts.All(x => x.Confirmed),
                }).ToList(),
            });
        }

        private static object PatientList(PaymentProofService.Transfer t) =>
            t.Parts.Select(x => new { x.ChildId, x.Name, x.Amount, x.InvoiceIds, x.Confirmed }).ToList();

        // GET /api/PaymentProof/{id}/image  : the owning doctor, or the PA who uploaded it.
        [HttpGet("{proofId}/image")]
        public IActionResult Image(string proofId)
        {
            var id = AuthContext.Current;
            if (id == null) return NoToken();
            var p = _db.PaymentProofs.AsNoTracking().FirstOrDefault(x => x.Id == proofId);
            if (p == null) return NotFound(new { IsSuccess = false, Message = "Picture not found." });
            bool ok = (id.Role == "DOCTOR" && id.DoctorId == p.DoctorId) || (id.Role == "PA" && id.PaId == p.PaId);
            if (!ok) return Denied();
            Response.Headers["Cache-Control"] = "no-store";
            if (p.DeletedAt.HasValue) return StatusCode(410, new { IsSuccess = false, Message = "Picture deleted after 7 days." });
            var img = _db.PaymentProofImages.AsNoTracking().FirstOrDefault(x => x.ProofId == proofId);
            if (img == null) return StatusCode(410, new { IsSuccess = false, Message = "Picture deleted after 7 days." });
            return File(img.Bytes, p.Mime);
        }

        public class NewPhotoDTO { public string? Note { get; set; } }

        // PATCH /api/PaymentProof/{id}/new-photo  {Note}: the owning doctor rejects the screenshot and asks
        // the PA for a new one. The payment itself is unchanged. Spec section 5.1.
        [HttpPatch("{proofId}/new-photo")]
        public IActionResult NewPhoto(string proofId, [FromBody] NewPhotoDTO? dto)
        {
            lock (PaymentProofService.LockFor(LockKey())) return AskNewPhoto(proofId, dto);
        }

        private IActionResult AskNewPhoto(string proofId, NewPhotoDTO? dto)
        {
            var (p, no) = OwnPicture(proofId);
            if (p == null) return no!;
            if (p.DeletedAt.HasValue) return Fail("This picture was already deleted after 7 days.");
            if (p.NewPhotoAt.HasValue) return Fail("A new photo was already asked for.");

            var links = _db.PaymentProofLinks.AsNoTracking().Where(l => l.ProofId == p.Id && l.SeparatedAt == null).ToList();
            var doseIds = links.Where(l => l.ScheduleId.HasValue).Select(l => l.ScheduleId!.Value).ToList();
            var saleIds = links.Where(l => l.DirectSaleId.HasValue).Select(l => l.DirectSaleId!.Value).ToList();
            var doses = _db.Schedules.AsNoTracking().Where(s => doseIds.Contains(s.Id)).ToList();
            bool confirmed = PaymentProofService.AnyDoseConfirmed(_db, doses)
                || _db.DirectSales.Any(d => saleIds.Contains(d.Id) && d.IsConfirmedByDoctor);
            if (confirmed) return Fail("This payment is already confirmed.");

            string note = (dto?.Note ?? "").Trim();
            if (note.Length > 255) note = note.Substring(0, 255);
            p.NewPhotoAt = DateTime.UtcNow;
            p.NewPhotoByUserId = AuthContext.Current!.UserId;
            p.NewPhotoNote = note.Length == 0 ? null : note;
            FinancialAudit.Stamp(_db, "PaymentProofNewPhoto", doctorId: p.DoctorId, childId: p.ChildId,
                detail: new { proofId = p.Id, paId = p.PaId, note = p.NewPhotoNote });
            _db.SaveChanges();
            return Ok(new { IsSuccess = true, Message = "Screenshot sent back. Payment unchanged." });
        }

        // GET /api/PaymentProof/mine  : the PA's Online payments that need a photo, plus last 7 days with one.
        [HttpGet("mine")]
        public IActionResult Mine()
        {
            var id = AuthContext.Current;
            if (id == null) return NoToken();
            if (id.Role != "PA" || !id.PaId.HasValue || !id.DoctorId.HasValue) return Denied();
            var start = PaymentProofService.StartDay(_db, id.DoctorId.Value);
            var items = PaymentProofService.ForPa(_db, id.DoctorId.Value, id.PaId.Value);
            Response.Headers["Cache-Control"] = "no-store";
            return Ok(new
            {
                IsSuccess = true,
                ResponseData = new
                {
                    Enabled = start.HasValue,
                    StartDay = start.HasValue ? start.Value.ToString("yyyy-MM-dd") : null,
                    NeededCount = items.Count(x => !x.HasPhoto),
                    Items = items.Select(x => new { x.Kind, x.ChildId, x.Name, x.Day, x.Amount, x.ScheduleIds, x.SaleBillNo, x.HasPhoto, x.ProofId, x.Doses, x.NewPhotoAsked, x.NewPhotoNote, x.Patients }),
                    // "Same transfer as ..." on the next patient of that day: receipts with money left (T1).
                    Transfers = PaymentProofService.OffersForPa(_db, id.DoctorId.Value, id.PaId.Value).Select(t => new
                    {
                        ProofId = t.Proof.Id, Day = t.Days.Min().ToString("yyyy-MM-dd"), t.Names, Patients = t.Parts.Count,
                        t.Proof.ReceiptAmount, t.Total, Left = Left(t), Time = Pkt.Format(t.Proof.CreatedAt, "h:mm tt"),
                    }).ToList(),
                }
            });
        }

        // "Ali + 1 more, 05 Dec", the text the "Same picture as" warning uses.
        private static string? AlsoOn(PaymentProofService.Transfer t, List<PaymentProofService.Part> others) => others.Count == 0 ? null
            : others[0].Name + (others.Count > 1 ? " + " + (others.Count - 1) + " more" : "") + ", " + Pkt.Format(t.Proof.CreatedAt, "dd MMM");

        // GET /api/PaymentProof/status  : the doctor's proof status per invoice and per direct-sale bill.
        // transfers=true: the screen shows Transfer (one receipt, several patients). Screens from before that do not send
        // it and keep their red "Same picture as" for patients sharing a picture, so the doctor is always told.
        [HttpGet("status")]
        public IActionResult Status([FromQuery] bool transfers = false)
        {
            var id = AuthContext.Current;
            if (id == null) return NoToken();
            if (id.Role != "DOCTOR" || !id.DoctorId.HasValue) return Denied();
            var start = PaymentProofService.StartDay(_db, id.DoctorId.Value);
            var (inv, sales) = PaymentProofService.StatusesForDoctor(_db, id.DoctorId.Value);
            var invIds = inv.Keys.ToList();
            var bankInv = _db.InvoiceSubmissions.AsNoTracking().Where(i => invIds.Contains(i.Id) && i.BankAmount.HasValue)
                .ToDictionary(i => i.Id, i => i.BankAmount);
            Response.Headers["Cache-Control"] = "no-store";
            return Ok(new
            {
                IsSuccess = true,
                ResponseData = new
                {
                    Enabled = start.HasValue,
                    StartDay = start.HasValue ? start.Value.ToString("yyyy-MM-dd") : null,
                    Invoices = inv.Select(kv => new { InvoiceSubmissionId = kv.Key, kv.Value.ProofStatus, kv.Value.ProofId, kv.Value.NewPhotoNote, kv.Value.Mixed,
                                                      SamePictureAs = kv.Value.SamePictureAs ?? (transfers || kv.Value.Transfer == null ? null
                                                          : AlsoOn(kv.Value.Transfer, kv.Value.Transfer.Parts.Where(x => !x.InvoiceIds.Contains(kv.Key)).ToList())),
                                                      Transfer = TransferBody(kv.Value),
                                                      BankAmount = bankInv.TryGetValue(kv.Key, out var b) ? b : null }),
                    Sales = sales.Select(kv => new { SaleBillNo = kv.Key, kv.Value.ProofStatus, kv.Value.ProofId, kv.Value.NewPhotoNote, kv.Value.SamePictureAs, Transfer = TransferBody(kv.Value) }),
                }
            });
        }

        // Everything the picture covers against the amount on the receipt; null without a picture. Several invoices can carry
        // the same ProofId: the page shows them as one transfer.
        private static object? TransferBody(PaymentProofService.Status s) => s.Transfer == null ? null : new
        {
            Patients = PatientList(s.Transfer), Total = s.Transfer.Total, s.Transfer.Proof.ReceiptAmount,
            s.Transfer.Verdict, s.Transfer.Difference, s.Compare,
        };

        private static string? Trunc(string? s, int n) => string.IsNullOrEmpty(s) ? null : (s.Length <= n ? s : s.Substring(0, n));
    }
}
