using System;
using System.Collections.Generic;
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
    // Online payment screenshots. Spec: ONLINE_PAYMENT_PROOF_SPEC.md section 6.2.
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

        // POST /api/PaymentProof   multipart: image + (scheduleIds = "1,2,3" | saleBillNo)
        [HttpPost]
        [RequestSizeLimit(400_000)]
        [RequestFormLimits(MultipartBodyLengthLimit = 400_000)]
        public async Task<IActionResult> Upload([FromForm] IFormFile? image, [FromForm] string? scheduleIds, [FromForm] string? saleBillNo)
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
            var sha = PaymentProofService.Sha256Hex(bytes);

            List<long> doseIds = new List<long>();
            List<DirectSale> saleRows = new List<DirectSale>();
            long? childId = null;

            if (!string.IsNullOrWhiteSpace(scheduleIds))
            {
                foreach (var part in scheduleIds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    if (long.TryParse(part, out var x)) doseIds.Add(x);
                doseIds = doseIds.Distinct().ToList();
                if (doseIds.Count == 0 || doseIds.Count > 30) return Fail("No payment chosen.");
            }
            else if (!string.IsNullOrWhiteSpace(saleBillNo)) { }
            else return Fail("No payment chosen.");

            using var tx = await _db.Database.BeginTransactionAsync();

            List<long> linkScheduleIds = new List<long>();
            List<long> linkSaleIds = new List<long>();
            if (doseIds.Count > 0)
            {
                // The visit's doses this PA collected Online (a dose the doctor gave has no PA collector: skipped).
                var online = PaymentProofService.OnlineDoses(_db, doctorId, start.Value).Where(s => doseIds.Contains(s.Id)).ToList();
                if (online.Count == 0)
                    return Fail("This payment is not an Online payment from the start day, so it takes no screenshot.");
                var doses = online.Where(s => s.PaymentCollectorPaId == paId).ToList();
                if (doses.Count == 0) return Fail("Only the PA who collected this payment can add its screenshot.");
                if (doses.Select(s => s.ChildId).Distinct().Count() != 1) return Fail("One screenshot covers one patient's visit.");
                if (PaymentProofService.AnyDoseConfirmed(_db, doses)) return Fail("The doctor already confirmed this payment.");
                childId = doses[0].ChildId;
                linkScheduleIds = doses.Select(s => s.Id).ToList();
            }
            else
            {
                saleRows = PaymentProofService.OnlineSales(_db, doctorId, start.Value).Where(d => d.SaleBillNo == saleBillNo).ToList();
                if (saleRows.Count == 0) return Fail("This sale is not an Online payment from the start day, so it takes no screenshot.");
                if (saleRows.Any(d => d.PaymentCollectorPaId != paId)) return Fail("Only the PA who collected this payment can add its screenshot.");
                if (saleRows.Any(d => d.IsConfirmedByDoctor)) return Fail("The doctor already confirmed this payment.");
                linkSaleIds = saleRows.Select(d => d.Id).ToList();
            }

            // One current picture per payment (rule 3). The same picture again returns the existing one.
            var existingLinks = linkScheduleIds.Count > 0
                ? _db.PaymentProofLinks.Where(l => l.ScheduleId.HasValue && linkScheduleIds.Contains(l.ScheduleId.Value)).Select(l => l.ProofId).Distinct().ToList()
                : _db.PaymentProofLinks.Where(l => l.DirectSaleId.HasValue && linkSaleIds.Contains(l.DirectSaleId.Value)).Select(l => l.ProofId).Distinct().ToList();
            var current = _db.PaymentProofs.Where(p => existingLinks.Contains(p.Id) && p.UnlinkedAt == null).OrderByDescending(p => p.CreatedAt).FirstOrDefault();
            if (current != null)
            {
                if (current.NewPhotoAt.HasValue && current.Sha256 == sha)
                    return Fail("The doctor asked for a new photo. Please send a different picture.");
                if (current.Sha256 == sha && current.PaId == paId)
                    return Ok(new { IsSuccess = true, Message = "Screenshot already added.", ResponseData = new { ProofId = current.Id, SamePictureAs = (string?)null } });
                if (!current.NewPhotoAt.HasValue && !current.DeletedAt.HasValue)
                    return Fail("This payment already has a screenshot.");
                current.UnlinkedAt = DateTime.UtcNow;
            }

            var now = DateTime.UtcNow;
            var proof = new PaymentProof
            {
                Id = Guid.NewGuid().ToString(),
                DoctorId = doctorId, PaId = paId, ChildId = childId,
                Mime = mime, SizeBytes = bytes.Length, Sha256 = sha,
                ClientVersion = Trunc(Request.Headers["X-Client-Version"].ToString(), 30),
                CreatedAt = now, DeleteAfter = now.AddDays(PaymentProofService.KeepDays),
            };
            _db.PaymentProofs.Add(proof);
            _db.PaymentProofImages.Add(new PaymentProofImage { ProofId = proof.Id, Bytes = bytes });
            foreach (var s in linkScheduleIds) _db.PaymentProofLinks.Add(new PaymentProofLink { ProofId = proof.Id, ScheduleId = s });
            foreach (var d in linkSaleIds) _db.PaymentProofLinks.Add(new PaymentProofLink { ProofId = proof.Id, DirectSaleId = d });
            await _db.SaveChangesAsync();
            await tx.CommitAsync();

            // Warning only (D4): the same picture on another child's payment.
            var other = _db.PaymentProofs.AsNoTracking()
                .Where(o => o.DoctorId == doctorId && o.Sha256 == sha && o.Id != proof.Id)
                .OrderBy(o => o.CreatedAt).ToList()
                .FirstOrDefault(o => o.ChildId != childId || Pkt.DayKey(o.CreatedAt) != Pkt.DayKey(now));
            string? same = null;
            if (other != null)
            {
                string who = other.ChildId.HasValue
                    ? (_db.Childs.AsNoTracking().Where(c => c.Id == other.ChildId.Value).Select(c => c.Name).FirstOrDefault() ?? "another patient")
                    : "a direct sale";
                same = who + ", " + Pkt.Format(other.CreatedAt, "dd MMM");
            }
            return Ok(new { IsSuccess = true, Message = "Screenshot added", ResponseData = new { ProofId = proof.Id, SamePictureAs = same } });
        }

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
            var id = AuthContext.Current;
            if (id == null) return NoToken();
            if (id.Role != "DOCTOR" || !id.DoctorId.HasValue) return Denied();
            var p = _db.PaymentProofs.FirstOrDefault(x => x.Id == proofId);
            if (p == null) return NotFound(new { IsSuccess = false, Message = "Picture not found." });
            if (p.DoctorId != id.DoctorId.Value) return Denied();
            if (p.DeletedAt.HasValue) return Fail("This picture was already deleted after 7 days.");
            if (p.NewPhotoAt.HasValue) return Fail("A new photo was already asked for.");

            var links = _db.PaymentProofLinks.AsNoTracking().Where(l => l.ProofId == p.Id).ToList();
            var doseIds = links.Where(l => l.ScheduleId.HasValue).Select(l => l.ScheduleId!.Value).ToList();
            var saleIds = links.Where(l => l.DirectSaleId.HasValue).Select(l => l.DirectSaleId!.Value).ToList();
            var doses = _db.Schedules.AsNoTracking().Where(s => doseIds.Contains(s.Id)).ToList();
            bool confirmed = PaymentProofService.AnyDoseConfirmed(_db, doses)
                || _db.DirectSales.Any(d => saleIds.Contains(d.Id) && d.IsConfirmedByDoctor);
            if (confirmed) return Fail("This payment is already confirmed.");

            string note = (dto?.Note ?? "").Trim();
            if (note.Length > 255) note = note.Substring(0, 255);
            p.NewPhotoAt = DateTime.UtcNow;
            p.NewPhotoByUserId = id.UserId;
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
                    Items = items.Select(x => new { x.Kind, x.ChildId, x.Name, x.Day, x.Amount, x.ScheduleIds, x.SaleBillNo, x.HasPhoto, x.ProofId, x.Doses, x.NewPhotoAsked, x.NewPhotoNote }),
                }
            });
        }

        // GET /api/PaymentProof/status  : the doctor's proof status per invoice and per direct-sale bill.
        [HttpGet("status")]
        public IActionResult Status()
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
                    Invoices = inv.Select(kv => new { InvoiceSubmissionId = kv.Key, kv.Value.ProofStatus, kv.Value.ProofId, kv.Value.NewPhotoNote, kv.Value.SamePictureAs, kv.Value.Mixed,
                                                      BankAmount = bankInv.TryGetValue(kv.Key, out var b) ? b : null }),
                    Sales = sales.Select(kv => new { SaleBillNo = kv.Key, kv.Value.ProofStatus, kv.Value.ProofId, kv.Value.NewPhotoNote, kv.Value.SamePictureAs }),
                }
            });
        }

        private static string? Trunc(string? s, int n) => string.IsNullOrEmpty(s) ? null : (s.Length <= n ? s : s.Substring(0, n));
    }
}
