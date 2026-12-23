using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using VaccineAPI.Models;
using VaccineAPI.ModelDTO;
using VaccineAPI.Services;

namespace VaccineAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
    [Owns(OwnerKind.Doctor, "doctorId")]
    [Owns(OwnerKind.Clinic, "clinicId", "OnlineClinicId")]
    [Owns(OwnerKind.Child, "childId")]
    [Owns(OwnerKind.Pa, "paId")]
    public class PaCashHandoverController : ControllerBase
    {
        private readonly Context _db;
        private readonly IConfiguration _config;
        // One constructor only: a second overload makes ASP.NET controller activation ambiguous and
        // takes every endpoint on this controller down. `config` is optional so unit tests can omit it.
        public PaCashHandoverController(Context db, IConfiguration config = null) { _db = db; _config = config; }

        // Batch version: returns a dictionary keyed by (PaId, ClinicId)
        // One query for collections, one for handovers — no N+1.
        private Dictionary<(long PaId, long ClinicId), decimal> BatchCashInHand(
            IEnumerable<(long PaId, long ClinicId)> pairs,
            List<long> clinicIds)
        {
            var paIds = pairs.Select(p => p.PaId).Distinct().ToList();

            var collected = _db.Schedules
                .Include(s => s.Child)
                .Where(s => (paIds.Contains(s.GivenByPaId ?? 0) || paIds.Contains(s.PaymentCollectorPaId ?? 0))
                         && s.IsDone == true
                         && s.PaymentMode == "Cash"
                         && clinicIds.Contains(s.Child.ClinicId)
                         && s.Amount != null)
                .GroupBy(s => new
                {
                    PaId     = s.PaymentCollectorPaId.HasValue ? s.PaymentCollectorPaId.Value : s.GivenByPaId.Value,
                    ClinicId = s.Child.ClinicId
                })
                .Select(g => new { g.Key.PaId, g.Key.ClinicId, Total = g.Sum(s => (decimal?)s.Amount) ?? 0m })
                .ToList();

            var directCollected = _db.DirectSales
                .Where(d => d.PaymentCollectorPaId.HasValue
                         && paIds.Contains(d.PaymentCollectorPaId.Value)
                         && d.PaymentMode == "Cash"
                         && d.IsPaymentApproved == true
                         && d.IsPaymentCollected == true
                         && clinicIds.Contains(d.ClinicId))
                .GroupBy(d => new { PaId = d.PaymentCollectorPaId.Value, d.ClinicId })
                .Select(g => new { g.Key.PaId, g.Key.ClinicId, Total = g.Sum(d => (decimal?)d.TotalSaleValue) ?? 0m })
                .ToList();

            var handedOver = _db.PaCashHandovers
                .Where(h => paIds.Contains(h.PaId) && clinicIds.Contains(h.ClinicId) && h.Status == "Confirmed")
                .GroupBy(h => new { h.PaId, h.ClinicId })
                .Select(g => new { g.Key.PaId, g.Key.ClinicId, Total = g.Sum(h => (decimal?)h.Amount) ?? 0m })
                .ToList();

            var result = new Dictionary<(long, long), decimal>();
            foreach (var pair in pairs)
            {
                var c = collected.FirstOrDefault(x => x.PaId == pair.PaId && x.ClinicId == pair.ClinicId);
                var d = directCollected.FirstOrDefault(x => x.PaId == pair.PaId && x.ClinicId == pair.ClinicId);
                var h = handedOver.FirstOrDefault(x => x.PaId == pair.PaId && x.ClinicId == pair.ClinicId);
                result[(pair.PaId, pair.ClinicId)] = (c?.Total ?? 0m) + (d?.Total ?? 0m) - (h?.Total ?? 0m);
            }
            return result;
        }

        private decimal ComputeCashInHand(long paId, long clinicId)
        {
            var totalCollected = _db.Schedules
                .Include(s => s.Child)
                .Where(s => (s.GivenByPaId == paId || (s.PaymentCollectorPaId == paId && s.IsPaymentCollected == true))
                         && s.IsDone == true
                         && s.PaymentMode == "Cash"
                         && s.Child.ClinicId == clinicId
                         && s.Amount != null)
                .Sum(s => (decimal?)s.Amount) ?? 0m;

            var directSaleCollected = _db.DirectSales
                .Where(d => d.PaymentCollectorPaId == paId
                         && d.PaymentMode == "Cash"
                         && d.IsPaymentApproved == true
                         && d.IsPaymentCollected == true
                         && d.ClinicId == clinicId)
                .Sum(d => (decimal?)d.TotalSaleValue) ?? 0m;

            var totalHandedOver = _db.PaCashHandovers
                .Where(h => h.PaId == paId && h.ClinicId == clinicId && h.Status == "Confirmed")
                .Sum(h => (decimal?)h.Amount) ?? 0m;

            return totalCollected + directSaleCollected - totalHandedOver;
        }

        // Registration type per child for the reconciliation Type filter: regular | epiplus | travel | special.
        // EPI Plus is stored as a regular child with IsEPIDone (same convention as registration).
        private Dictionary<long, string> ChildTypes(List<long> childIds)
        {
            return _db.Childs
                .Where(c => childIds.Contains(c.Id))
                .Select(c => new { c.Id, c.Type, c.IsEPIDone })
                .ToList()
                .ToDictionary(c => c.Id, c =>
                {
                    var t = (c.Type ?? "").Trim().ToLower();
                    if (t == "travel") return "travel";
                    if (t == "special" || t.StartsWith("custom")) return "special";
                    return c.IsEPIDone == true ? "epiplus" : "regular";
                });
        }

        // GET /api/PaCashHandover/cash-in-hand/{paId}/{clinicId}
        [HttpGet("cash-in-hand/{paId}/{clinicId}")]
        public IActionResult GetCashInHand(long paId, long clinicId)
        {
            var amount = ComputeCashInHand(paId, clinicId);
            return Ok(new { IsSuccess = true, Message = "OK", ResponseData = amount });
        }

        // POST /api/PaCashHandover
        [HttpPost]
        public IActionResult CreateHandover([FromBody] PaCashHandoverDTO dto)
        {
            var alreadyPending = _db.PaCashHandovers
                .Any(h => h.PaId == dto.PaId && h.ClinicId == dto.ClinicId && h.Status == "Pending");
            if (alreadyPending)
                return Ok(new { IsSuccess = false, Message = "A handover is already pending. Wait for the doctor to confirm." });

            var amount = ComputeCashInHand(dto.PaId, dto.ClinicId);
            if (amount <= 0)
                return Ok(new { IsSuccess = false, Message = "No cash to hand over." });

            var handover = new PaCashHandover
            {
                PaId = dto.PaId,
                ClinicId = dto.ClinicId,
                DoctorId = dto.DoctorId,
                Amount = amount,
                Status = "Pending",
                CreatedAt = DateTime.UtcNow
            };
            _db.PaCashHandovers.Add(handover);
            _db.SaveChanges();

            var pa = _db.PersonalAssistant.FirstOrDefault(p => p.Id == dto.PaId);
            var clinic = _db.Clinics.FirstOrDefault(c => c.Id == dto.ClinicId);

            VaccineAPI.Services.NotifyHelper.Add(_db, "CashHandoverPending", "DOCTOR", dto.DoctorId, "Cash handover to confirm",
                $"{(pa != null ? pa.Name : "A PA")} handed over Rs. {amount:N0}. Tap to confirm.", null, dto.ClinicId);
            _db.SaveChanges();

            var result = new PaCashHandoverDTO
            {
                Id = handover.Id,
                PaId = handover.PaId,
                PaName = pa != null ? pa.Name : "",
                ClinicId = handover.ClinicId,
                ClinicName = clinic != null ? clinic.Name : "",
                DoctorId = handover.DoctorId,
                Amount = handover.Amount,
                Status = handover.Status,
                CreatedAt = handover.CreatedAt,
                CashInHand = 0
            };
            return Ok(new { IsSuccess = true, Message = "Handover created.", ResponseData = result });
        }

        // GET /api/PaCashHandover/pending/{doctorId}
        [HttpGet("pending/{doctorId}")]
        public IActionResult GetPending(long doctorId)
        {
            var clinicIds = _db.Clinics
                .Where(c => c.DoctorId == doctorId)
                .Select(c => c.Id)
                .ToList();

            var handovers = _db.PaCashHandovers
                .Where(h => clinicIds.Contains(h.ClinicId) && h.Status == "Pending")
                .OrderByDescending(h => h.CreatedAt)
                .ToList();

            var paIds = handovers.Select(h => h.PaId).Distinct().ToList();
            var pas = _db.PersonalAssistant.Where(p => paIds.Contains(p.Id)).ToDictionary(p => p.Id, p => p.Name);
            var clinicMap = _db.Clinics.Where(c => clinicIds.Contains(c.Id)).ToDictionary(c => c.Id, c => c.Name);

            // Batch cash-in-hand computation
            var pairs = handovers.Select(h => (h.PaId, h.ClinicId)).Distinct().ToList();
            var cashInHandMap = BatchCashInHand(pairs, clinicIds);

            var result = handovers.Select(h => new PaCashHandoverDTO
            {
                Id = h.Id,
                PaId = h.PaId,
                PaName = pas.ContainsKey(h.PaId) ? pas[h.PaId] : "",
                ClinicId = h.ClinicId,
                ClinicName = clinicMap.ContainsKey(h.ClinicId) ? clinicMap[h.ClinicId] : "",
                DoctorId = h.DoctorId,
                Amount = h.Amount,
                Status = h.Status,
                CreatedAt = h.CreatedAt,
                ConfirmedAt = h.ConfirmedAt,
                CashInHand = cashInHandMap.ContainsKey((h.PaId, h.ClinicId)) ? cashInHandMap[(h.PaId, h.ClinicId)] : 0m
            }).ToList();

            return Ok(new { IsSuccess = true, Message = "OK", ResponseData = result });
        }

        // GET /api/PaCashHandover/history/{paId}/{clinicId}
        [HttpGet("history/{paId}/{clinicId}")]
        public IActionResult GetHistory(long paId, long clinicId)
        {
            var handovers = _db.PaCashHandovers
                .Where(h => h.PaId == paId && h.ClinicId == clinicId)
                .OrderByDescending(h => h.CreatedAt)
                .ToList();

            var clinic = _db.Clinics.FirstOrDefault(c => c.Id == clinicId);
            var pa = _db.PersonalAssistant.FirstOrDefault(p => p.Id == paId);

            var result = handovers.Select(h => new PaCashHandoverDTO
            {
                Id = h.Id,
                PaId = h.PaId,
                PaName = pa != null ? pa.Name : "",
                ClinicId = h.ClinicId,
                ClinicName = clinic != null ? clinic.Name : "",
                DoctorId = h.DoctorId,
                Amount = h.Amount,
                Status = h.Status,
                CreatedAt = h.CreatedAt,
                ConfirmedAt = h.ConfirmedAt,
                RejectionNote = h.RejectionNote
            }).ToList();

            var cashInHand = ComputeCashInHand(paId, clinicId);
            return Ok(new { IsSuccess = true, Message = "OK", ResponseData = result, CashInHand = cashInHand });
        }

        // PATCH /api/PaCashHandover/{id}/confirm
        [HttpPatch("{id}/confirm")]
        public IActionResult Confirm(long id, [FromQuery] long doctorId, [FromQuery] decimal? counted = null)
        {
            var handover = _db.PaCashHandovers.FirstOrDefault(h => h.Id == id);
            if (handover == null)
                return Ok(new { IsSuccess = false, Message = "Handover not found." });
            if (handover.DoctorId != doctorId)
                return Ok(new { IsSuccess = false, Message = "Not authorised to confirm this handover." });
            if (handover.Status != "Pending")
                return Ok(new { IsSuccess = false, Message = "Handover is not pending." });
            // Counted-amount rule: a handover is confirmed only when the cash the doctor counted
            // equals the amount the PA declared. A mismatch is sent back, never partly confirmed.
            if (counted.HasValue && counted.Value != handover.Amount)
                return Ok(new { IsSuccess = false, Message = $"Counted Rs. {counted.Value:N0} does not match the handover of Rs. {handover.Amount:N0}. Send it back to the PA instead." });

            handover.Status = "Confirmed";
            handover.ConfirmedAt = DateTime.UtcNow;
            VaccineAPI.Services.NotifyHelper.Add(_db, "CashHandoverConfirmed", "PA", handover.PaId, "Cash handover confirmed",
                $"Your cash handover of Rs. {handover.Amount:N0} was confirmed.", null, handover.ClinicId);
            _db.SaveChanges();
            return Ok(new { IsSuccess = true, Message = "Handover confirmed." });
        }

        // PATCH /api/PaCashHandover/invoice/{invoiceId}/cancel-deleted-patient?doctorId=
        // Doctor-only. The patient behind this invoice no longer exists, so the visit it billed was
        // reversed or never happened: the invoice is voided and the PA stops owing the money.
        // No typed reason: "patient deleted" is the reason, written to the audit log automatically.
        [HttpPatch("invoice/{invoiceId}/cancel-deleted-patient")]
        public IActionResult CancelDeletedPatientInvoice(long invoiceId, [FromQuery] long doctorId)
        {
            var inv = _db.InvoiceSubmissions.FirstOrDefault(i => i.Id == invoiceId);
            if (inv == null)
                return Ok(new { IsSuccess = false, Message = "Invoice not found." });
            if (inv.DoctorId != doctorId)
                return Ok(new { IsSuccess = false, Message = "Not authorised to cancel this payment." });
            if (inv.InvoiceStatus == "Cancelled")
                return Ok(new { IsSuccess = false, Message = "This payment is already cancelled." });
            if (_db.Childs.Any(c => c.Id == inv.ChildId))
                return Ok(new { IsSuccess = false, Message = "The patient still exists. Only payments of deleted patients can be cancelled here." });

            var snap = VaccineAPI.Services.PatientDeleteService.Snapshots(_db, new List<long> { inv.ChildId });
            var name = snap.ContainsKey(inv.ChildId) ? snap[inv.ChildId].Name : "";
            var wasConfirmed = inv.IsConfirmedByDoctor;
            var amount = inv.TotalAmount;

            inv.InvoiceStatus = "Cancelled";
            inv.HasPendingAmendment = false;
            inv.PendingHandover = false;
            foreach (var am in _db.InvoiceAmendments.Where(x => x.InvoiceSubmissionId == inv.Id
                         && !x.IsApprovedByDoctor && !x.IsRejectedByDoctor).ToList())
                am.IsRejectedByDoctor = true;

            // The assignment that owns this invoice closes with it (moves to Closed in Tracking).
            var asg = _db.PAAssignments.Where(a => a.InvoiceSubmissionId == inv.Id && !a.IsCancelled).ToList();
            foreach (var a in asg)
            {
                a.IsCancelled = true;
                a.CancelledAt = DateTime.UtcNow;
                a.CancelReason = "Cancelled by doctor, patient deleted";
                a.CancelledBy = "DOCTOR";
                VaccineAPI.Services.AssignmentAudit.Add(_db, "Cancelled", a, "DOCTOR", doctorId,
                    $"Payment Rs. {amount:N0} cancelled: patient deleted", "Patient deleted",
                    new { invoiceId = inv.Id, amount, wasConfirmed, patientName = name });
            }
            _db.PaActivityLogs.Add(new PaActivityLog
            {
                PaId = inv.PaId,
                DoctorId = doctorId,
                ClinicId = inv.ClinicId,
                PatientId = inv.ChildId,
                ActionCode = "AsgPaymentCancelledDeletedPatient",
                Description = $"Payment Rs. {amount:N0} cancelled by doctor: patient deleted",
                Notes = Newtonsoft.Json.JsonConvert.SerializeObject(new
                {
                    invoiceId = inv.Id, amount, wasConfirmed, patientName = name, mode = inv.PaymentMode, doctorId
                }),
                ActionDate = DateTime.UtcNow
            });
            if (inv.PaId.HasValue)
                VaccineAPI.Services.NotifyHelper.Add(_db, "PaymentCancelled", "PA", inv.PaId.Value, "Payment cancelled",
                    $"Rs. {amount:N0} for a deleted patient was cancelled by the doctor. You no longer owe it.", null, inv.ClinicId);
            _db.SaveChanges();
            return Ok(new { IsSuccess = true, Message = "Payment cancelled. The PA no longer owes it." });
        }

        // GET /api/PaCashHandover/stock-used-by-deleted-patients/{doctorId}
        // Safety net: stock the ledger still shows as consumed by a dose whose schedule row no longer
        // exists (patients deleted before the reverse option existed). Each can be restored once.
        [HttpGet("stock-used-by-deleted-patients/{doctorId}")]
        public IActionResult StockUsedByDeletedPatients(long doctorId)
        {
            var gives = _db.InventoryTransactions
                .Where(t => t.DoctorId == doctorId && t.SourceType == InventoryTransactionType.Administer
                         && t.ConsumesStock && t.QuantityDelta < 0
                         && !_db.Schedules.Any(s => s.Id == t.SourceId))
                .OrderByDescending(t => t.Id).Take(500).ToList();
            var ids = gives.Select(g => (long?)g.Id).ToList();
            var reversed = new HashSet<long?>(_db.InventoryTransactions
                .Where(t => t.ReversesTransactionId != null && ids.Contains(t.ReversesTransactionId))
                .Select(t => t.ReversesTransactionId).ToList());
            var live = gives.Where(g => !reversed.Contains(g.Id)).ToList();
            var brandIds = live.Select(g => g.BrandId).Distinct().ToList();
            var brandNames = _db.Brands.Where(b => brandIds.Contains(b.Id)).ToList().ToDictionary(b => b.Id, b => b.Name ?? "");
            var clinicNames = _db.Clinics.Where(c => c.DoctorId == doctorId).ToDictionary(c => c.Id, c => c.Name ?? "");
            var rows = live.Select(g => new
            {
                ScheduleId = g.SourceId,
                BrandId = g.BrandId,
                Brand = brandNames.ContainsKey(g.BrandId) ? brandNames[g.BrandId] : "",
                Lot = g.BatchLot ?? "",
                Date = g.EventDate.ToString("yyyy-MM-dd"),
                ClinicId = g.ClinicId,
                ClinicName = clinicNames.ContainsKey(g.ClinicId) ? clinicNames[g.ClinicId] : "",
                Units = -g.QuantityDelta
            }).ToList();
            return Ok(new { IsSuccess = true, ResponseData = rows });
        }

        // PATCH /api/PaCashHandover/restore-orphan-stock?doctorId=&scheduleId=
        [HttpPatch("restore-orphan-stock")]
        public IActionResult RestoreOrphanStock([FromQuery] long doctorId, [FromQuery] long scheduleId)
        {
            if (_db.Schedules.Any(s => s.Id == scheduleId))
                return Ok(new { IsSuccess = false, Message = "That dose still belongs to a patient. Ungive it from the patient instead." });
            var give = _db.InventoryTransactions
                .Where(t => t.DoctorId == doctorId && t.SourceType == InventoryTransactionType.Administer
                         && t.SourceId == scheduleId && t.ConsumesStock)
                .OrderByDescending(t => t.Id).FirstOrDefault();
            if (give == null)
                return Ok(new { IsSuccess = false, Message = "No stock movement found for that dose." });
            var inv = new VaccineAPI.Services.InventoryTransactionService(_db);
            if (!inv.HasLiveGive(scheduleId))
                return Ok(new { IsSuccess = false, Message = "That stock was already restored." });
            inv.UnadministerSync(doctorId, give.ClinicId, give.BrandId, scheduleId, Pkt.Today());
            _db.PaActivityLogs.Add(new PaActivityLog
            {
                DoctorId = doctorId,
                ClinicId = give.ClinicId,
                ActionCode = "StockRestoredDeletedPatient",
                Description = "Stock restored: dose of a deleted patient",
                Notes = Newtonsoft.Json.JsonConvert.SerializeObject(new { scheduleId, give.BrandId, give.BatchLot, give.EventDate }),
                ActionDate = DateTime.UtcNow
            });
            _db.SaveChanges();
            return Ok(new { IsSuccess = true, Message = "Stock restored." });
        }

        // PATCH /api/PaCashHandover/{id}/reject
        [HttpPatch("{id}/reject")]
        public IActionResult Reject(long id, [FromBody] PaCashHandoverDTO dto)
        {
            var handover = _db.PaCashHandovers.FirstOrDefault(h => h.Id == id);
            if (handover == null)
                return Ok(new { IsSuccess = false, Message = "Handover not found." });
            if (handover.DoctorId != dto.DoctorId)
                return Ok(new { IsSuccess = false, Message = "Not authorised to reject this handover." });
            if (handover.Status != "Pending")
                return Ok(new { IsSuccess = false, Message = "Handover is not pending." });

            handover.Status = "Rejected";
            handover.RejectionNote = dto.RejectionNote;
            VaccineAPI.Services.NotifyHelper.Add(_db, "CashHandoverRejected", "PA", handover.PaId, "Cash handover rejected",
                $"Your cash handover of Rs. {handover.Amount:N0} was rejected." + (string.IsNullOrEmpty(dto.RejectionNote) ? "" : " Reason: " + dto.RejectionNote), null, handover.ClinicId);
            _db.SaveChanges();

            // Notify PA by email (fire-and-forget)
            var pa = _db.PersonalAssistant.FirstOrDefault(p => p.Id == handover.PaId);
            if (pa != null && !string.IsNullOrEmpty(pa.Email))
            {
                var reason = !string.IsNullOrEmpty(dto.RejectionNote) ? dto.RejectionNote : "No reason given";
                var handoverDoctor = _db.Doctors.FirstOrDefault(d => d.Id == handover.DoctorId);
                var handoverSender = EmailSenderResolver.Resolve(handoverDoctor, _db);
                _ = Task.Run(() => UserEmail.SendEmail(
                    pa.Email,
                    $"Hi {pa.Name},<br><br>Your cash handover of <b>Rs. {handover.Amount:N0}</b> has been <b>rejected</b>.<br>Reason: {reason}<br><br>Please re-submit the handover after resolving the issue.",
                    "Cash Handover Rejected",
                    sender: handoverSender
                ));
            }

            return Ok(new { IsSuccess = true, Message = "Handover rejected." });
        }

        // GET /api/PaCashHandover/daily-summary/{doctorId}?date=YYYY-MM-DD
        // CashTotal / OnlineTotal reflect that date only.
        // LifetimeHandedOver and PendingCash reflect cumulative lifetime balance (correct for running ledger).
        [HttpGet("daily-summary/{doctorId}")]
        public IActionResult GetDailySummary(long doctorId, [FromQuery] string date = null)
        {
            DateTime targetDate;
            try { targetDate = date != null ? DateTime.Parse(date).Date : Pkt.NowWall().Date; }
            catch { targetDate = Pkt.NowWall().Date; }

            var clinicIds = _db.Clinics
                .Where(c => c.DoctorId == doctorId)
                .Select(c => c.Id)
                .ToList();

            // DoneAt is stored as UTC; convert to PKT (UTC+5) before comparing calendar dates
            // so a vaccine given late at night PKT isn't attributed to the previous UTC day.
            var rows = _db.Schedules
                .Include(s => s.Child)
                .Include(s => s.Dose).ThenInclude(d => d.Vaccine)
                .Where(s => s.IsDone
                    && s.DoneAt.HasValue
                    && clinicIds.Contains(s.Child.ClinicId))
                .ToList()
                .Where(s => s.DoneAt.Value.AddHours(Pkt.OffsetHours).Date == targetDate)
                .ToList();

            var paRows = rows.Where(s => s.PaymentCollectorPaId.HasValue).ToList();
            var paIds = paRows.Select(s => s.PaymentCollectorPaId.Value).Distinct().ToList();
            var paNames = _db.PersonalAssistant
                .Where(p => paIds.Contains(p.Id))
                .ToDictionary(p => p.Id, p => p.Name);

            // Batch lifetime handover totals for all PA-clinic pairs
            var paClinics = paRows
                .Select(s => (PaId: s.PaymentCollectorPaId.Value, ClinicId: s.Child.ClinicId))
                .Distinct().ToList();
            var cashInHandMap = BatchCashInHand(paClinics, clinicIds);

            // Batch lifetime confirmed handovers per PA across all their clinics
            var lifetimeHandedOver = _db.PaCashHandovers
                .Where(h => paIds.Contains(h.PaId) && clinicIds.Contains(h.ClinicId) && h.Status == "Confirmed")
                .GroupBy(h => h.PaId)
                .Select(g => new { PaId = g.Key, Total = g.Sum(h => (decimal?)h.Amount) ?? 0m })
                .ToDictionary(x => x.PaId, x => x.Total);

            var summary = paIds.Select(paId =>
            {
                var paSchedules = paRows.Where(s => s.PaymentCollectorPaId == paId).ToList();
                var firstClinicId = paSchedules.FirstOrDefault()?.Child?.ClinicId ?? 0;
                // Collectable total: everything this PA is assigned to collect on, whether or
                // not the money has actually changed hands yet. Do NOT rename this back to
                // "cash total" — it is a responsibility figure, not proof cash is in hand.
                var cashCollectableTotal = paSchedules
                    .Where(s => s.PaymentMode == "Cash")
                    .Sum(s => (decimal?)s.Amount) ?? 0m;
                var onlineCollectableTotal = paSchedules
                    .Where(s => s.PaymentMode != "Cash")
                    .Sum(s => (decimal?)s.Amount) ?? 0m;
                var breakdown = paSchedules.Select(s => new {
                    ScheduleId = s.Id,
                    ChildName = s.Child?.Name ?? "",
                    VaccineName = s.Dose?.Vaccine?.Name ?? s.Dose?.Name ?? "",
                    Amount = s.Amount ?? 0m,
                    PaymentMode = s.PaymentMode,
                    OnlineService = s.OnlineService,
                    IsPaymentApproved = s.IsPaymentApproved,
                    IsPaymentCollected = s.IsPaymentCollected,
                    PaymentApprovedAt = s.PaymentApprovedAt,
                    // Manager gave this dose; this PA only collected/recorded payment — the
                    // per-PA bucket above is still correct (this PA really did handle the cash),
                    // but the row itself should read "Manager/(PA Name)" not just the PA's name.
                    GivenByManagerId = s.GivenByManagerId
                }).ToList();
                return new {
                    PaId = paId,
                    PaName = paNames.ContainsKey(paId) ? paNames[paId] : "",
                    // Named "Collectable" — this PA's assigned responsibility for the date, not a
                    // claim that the cash/online payment has actually been received yet. See
                    // per-row IsPaymentCollected in Schedules below for what's actually been paid.
                    CashCollectableTotal = cashCollectableTotal,
                    OnlineCollectableTotal = onlineCollectableTotal,
                    // Labelled "Lifetime" so callers know this is not today-only
                    LifetimeHandedOver = lifetimeHandedOver.ContainsKey(paId) ? lifetimeHandedOver[paId] : 0m,
                    PendingCash = cashInHandMap.ContainsKey((paId, firstClinicId)) ? cashInHandMap[(paId, firstClinicId)] : 0m,
                    Schedules = breakdown
                };
            }).ToList();

            var doctorRows = rows.Where(s => !s.PaymentCollectorPaId.HasValue && s.IsPaymentCollected).ToList();
            object doctorEntry = null;
            if (doctorRows.Any())
            {
                var doctorBreakdown = doctorRows.Select(s => new {
                    ScheduleId = s.Id,
                    ChildName = s.Child?.Name ?? "",
                    VaccineName = s.Dose?.Vaccine?.Name ?? s.Dose?.Name ?? "",
                    Amount = s.Amount ?? 0m,
                    PaymentMode = s.PaymentMode,
                    OnlineService = s.OnlineService,
                    IsPaymentApproved = s.IsPaymentApproved,
                    IsPaymentCollected = s.IsPaymentCollected,
                    PaymentApprovedAt = s.PaymentApprovedAt
                }).ToList();
                doctorEntry = new {
                    PaId = (long?)null,
                    PaName = "Doctor",
                    CashCollectableTotal = doctorRows.Where(s => s.PaymentMode == "Cash").Sum(s => (decimal?)s.Amount) ?? 0m,
                    OnlineCollectableTotal = doctorRows.Where(s => s.PaymentMode != "Cash").Sum(s => (decimal?)s.Amount) ?? 0m,
                    LifetimeHandedOver = 0m,
                    PendingCash = 0m,
                    Schedules = doctorBreakdown
                };
            }

            var pending = _db.PaCashHandovers
                .Where(h => clinicIds.Contains(h.ClinicId) && h.Status == "Pending")
                .Select(h => new {
                    h.Id, h.PaId, h.ClinicId, h.Amount, h.Status, h.CreatedAt
                })
                .ToList();

            return Ok(new { IsSuccess = true, ResponseData = new { Summary = summary, DoctorEntry = doctorEntry, PendingHandovers = pending } });
        }

        // GET /api/PaCashHandover/outstanding/{doctorId}
        [HttpGet("outstanding/{doctorId}")]
        public IActionResult GetOutstanding(long doctorId)
        {
            var clinics = _db.Clinics
                .Where(c => c.DoctorId == doctorId)
                .ToList();
            var clinicIds = clinics.Select(c => c.Id).ToList();

            var paClinics = _db.Schedules
                .Include(s => s.Child)
                .Where(s => s.IsDone
                    && s.PaymentCollectorPaId.HasValue
                    && clinicIds.Contains(s.Child.ClinicId))
                .Select(s => new { PaId = s.PaymentCollectorPaId.Value, s.Child.ClinicId })
                .Distinct()
                .ToList();

            var paIds = paClinics.Select(x => x.PaId).Distinct().ToList();
            var paNames = _db.PersonalAssistant
                .Where(p => paIds.Contains(p.Id))
                .ToDictionary(p => p.Id, p => p.Name);
            var clinicMap = clinics.ToDictionary(c => c.Id, c => c.Name ?? "");

            // Batch cash-in-hand for all pairs
            var pairs = paClinics.Select(x => (x.PaId, x.ClinicId)).Distinct().ToList();
            var cashInHandMap = BatchCashInHand(pairs, clinicIds);

            var result = paClinics
                .Select(pc => new {
                    PaId = pc.PaId,
                    PaName = paNames.ContainsKey(pc.PaId) ? paNames[pc.PaId] : "",
                    ClinicId = pc.ClinicId,
                    ClinicName = clinicMap.ContainsKey(pc.ClinicId) ? clinicMap[pc.ClinicId] : "",
                    PendingCash = cashInHandMap.ContainsKey((pc.PaId, pc.ClinicId)) ? cashInHandMap[(pc.PaId, pc.ClinicId)] : 0m
                })
                .Where(x => x.PendingCash > 0)
                .OrderByDescending(x => x.PendingCash)
                .ToList();

            var pendingHandovers = _db.PaCashHandovers
                .Where(h => clinicIds.Contains(h.ClinicId) && h.Status == "Pending")
                .Select(h => new { h.Id, h.PaId, h.ClinicId, h.Amount, h.CreatedAt })
                .ToList();

            return Ok(new { IsSuccess = true, ResponseData = new { Outstanding = result, PendingHandovers = pendingHandovers } });
        }

        // GET /api/PaCashHandover/reconciliation/{doctorId}
        // Returns multiple row types in one list:
        //   RowType="Invoice"         — standard InvoiceSubmission rows (PA payable)
        //   RowType="UngiveReversal"  — pending ungive amendments awaiting doctor approve/reject
        //   RowType="EditReversal"    — pending invoice-edit amendments awaiting doctor approve/reject
        //   RowType="AwaitingInvoice" — assignment exists but no invoice yet (informational only, no actions)
        [HttpGet("reconciliation/{doctorId}")]
        public IActionResult GetReconciliation(
            long doctorId,
            [FromQuery] long? clinicId = null,
            [FromQuery] long? paId = null,
            [FromQuery] string fromDate = null,
            [FromQuery] string toDate = null,
            [FromQuery] string dateBasis = "entered")
        {
            DateTime? from = null;
            DateTime? to   = null;
            if (!string.IsNullOrEmpty(fromDate) && DateTime.TryParse(fromDate, out var fd)) from = fd.Date;
            if (!string.IsNullOrEmpty(toDate)   && DateTime.TryParse(toDate,   out var td)) to   = td.Date.AddDays(1);

            // The period filter applies to INVOICE rows by either the visit date ("visit" = InvoiceDate,
            // the dose's GivenDate) or the date the PA entered it ("entered" = SubmittedAt, PKT). It must
            // never hide money still owed: a PA back-entering an old visit gets an old InvoiceDate, which
            // fell outside any recent period and made the unconfirmed cash invisible. Unconfirmed invoices
            // therefore always pass the filter; the period only limits already-confirmed history.
            bool byVisit = string.Equals(dateBasis, "visit", StringComparison.OrdinalIgnoreCase);
            IQueryable<InvoiceSubmission> ApplyInvoicePeriod(IQueryable<InvoiceSubmission> q)
            {
                if (!from.HasValue && !to.HasValue) return q;
                var f = from; var t = to;
                if (byVisit)
                    return q.Where(i => !i.IsConfirmedByDoctor
                        || ((!f.HasValue || i.InvoiceDate.Date >= f.Value) && (!t.HasValue || i.InvoiceDate.Date < t.Value)));
                return q.Where(i => !i.IsConfirmedByDoctor
                    || ((!f.HasValue || i.SubmittedAt.AddHours(Pkt.OffsetHours).Date >= f.Value)
                        && (!t.HasValue || i.SubmittedAt.AddHours(Pkt.OffsetHours).Date < t.Value)));
            }
            bool InPeriod(InvoiceSubmission i)
            {
                var d = byVisit ? i.InvoiceDate.Date : i.SubmittedAt.AddHours(Pkt.OffsetHours).Date;
                return (!from.HasValue || d >= from.Value) && (!to.HasValue || d < to.Value);
            }

            var clinicIds = _db.Clinics
                .Where(c => c.DoctorId == doctorId)
                .Select(c => c.Id)
                .ToList();

            var paNames = _db.PersonalAssistant
                .Select(p => new { p.Id, p.Name })
                .ToList()
                .ToDictionary(p => p.Id, p => p.Name);

            var managerNames = _db.Manager
                .Select(m => new { m.Id, m.Name })
                .ToList()
                .ToDictionary(m => m.Id, m => m.Name);

            var clinicNames = _db.Clinics
                .Where(c => clinicIds.Contains(c.Id))
                .ToDictionary(c => c.Id, c => c.Name ?? "");

            // --- Part 1: Standard invoice rows ---
            // Excludes InvoiceStatus == "Cancelled" — a voided invoice (doctor's "Void invoice"
            // action, or the phantom-duplicate cleanup on 2026-09-16, see
            // invoicesubmissions_phantom_duplicate_void_backup_20260916) must disappear from
            // reconciliation entirely, not just sit there confirmable/double-countable. This
            // filter was previously missing — voiding an invoice set the flag but never actually
            // removed the row from this list.
            var invQuery = _db.InvoiceSubmissions
                .Where(i =>
                    i.PaId.HasValue &&
                    i.TotalAmount > 0 &&
                    i.DoctorId == doctorId &&
                    i.InvoiceStatus != "Cancelled" &&
                    (i.ClinicId == null || clinicIds.Contains(i.ClinicId.Value)));

            if (clinicId.HasValue) invQuery = invQuery.Where(i => i.ClinicId == clinicId.Value);
            if (paId.HasValue)     invQuery = invQuery.Where(i => i.PaId == paId.Value);
            invQuery = ApplyInvoicePeriod(invQuery);

            var invoices = invQuery.OrderByDescending(i => i.InvoiceDate).ToList();

            // A pending amendment (e.g. an approved-in-the-past edit that zeroed TotalAmount, or
            // one still awaiting approval on an invoice that would otherwise fail TotalAmount>0)
            // must never lose its landing row here — that was the actual cause of the "two rows,
            // two totals, no delete option" bug: the parent invoice fell out of `invoices` above
            // purely on the TotalAmount>0 check, so its pending amendment had nowhere to fold
            // into and rendered as a standalone EditReversal/UngiveReversal row instead (see the
            // fallback block below). Clinic/PA/date-range scoping is preserved — only the
            // TotalAmount>0 exclusion is bypassed, and only for invoices that actually have a
            // live pending amendment.
            var invoiceIdsAlreadyIncluded = invoices.Select(i => i.Id).ToHashSet();
            var orphanedByZeroAmountQuery = _db.InvoiceSubmissions
                .Where(i =>
                    i.PaId.HasValue &&
                    i.DoctorId == doctorId &&
                    i.InvoiceStatus != "Cancelled" &&
                    i.HasPendingAmendment &&
                    (i.ClinicId == null || clinicIds.Contains(i.ClinicId.Value)));
            if (clinicId.HasValue) orphanedByZeroAmountQuery = orphanedByZeroAmountQuery.Where(i => i.ClinicId == clinicId.Value);
            if (paId.HasValue)     orphanedByZeroAmountQuery = orphanedByZeroAmountQuery.Where(i => i.PaId == paId.Value);
            orphanedByZeroAmountQuery = ApplyInvoicePeriod(orphanedByZeroAmountQuery);

            var orphanedByZeroAmount = orphanedByZeroAmountQuery
                .Where(i => !invoiceIdsAlreadyIncluded.Contains(i.Id))
                .ToList();
            if (orphanedByZeroAmount.Count > 0)
                invoices = invoices.Concat(orphanedByZeroAmount).OrderByDescending(i => i.InvoiceDate).ToList();

            var invChildIds = invoices.Select(i => i.ChildId).Distinct().ToList();
            var childNames = _db.Childs
                .Where(c => invChildIds.Contains(c.Id))
                .ToDictionary(c => c.Id, c => c.Name ?? "");
            var childTypes = ChildTypes(invChildIds);
            // Patients that no longer exist: name them from the delete audit snapshot and flag the row
            // so the doctor sees "Patient deleted" (and Cancel) instead of a blank, anonymous row.
            var deletedSnapshots = VaccineAPI.Services.PatientDeleteService.Snapshots(
                _db, invChildIds.Where(id => !childNames.ContainsKey(id)).ToList());

            // Pending (unresolved) PA/Manager amendments, keyed by their invoice — folded onto
            // that invoice's row below instead of listed as a separate row. Before this, a PA or
            // Manager edit left the original Invoice row AND a new EditReversal/UngiveReversal
            // row both visible for the same visit: confirming the untouched Invoice row locked in
            // the stale pre-edit amount while the edit sat open forever, and the PA's own list only
            // ever showed one assignment — so the two rows here could never both be resolved by
            // parallel actions. One invoice now always renders as exactly one row. (Doctor's own
            // edits never reach this dictionary — they're auto-approved in the same call that
            // creates them, see ScheduleController's doctor-edit branch, so they never leave
            // HasPendingAmendment set.) Sourced from `invoices` AFTER the orphan-union above, so
            // every pending amendment whose parent is now present (original or unioned-in) folds
            // in here — this is what actually closes the fold-in gap; widening this dictionary
            // alone, without also widening `invoices`, would just silently drop the row instead
            // of fixing it.
            var invoiceIdsForAmendments = invoices.Select(i => i.Id).ToList();
            var pendingAmendmentByInvoiceId = _db.InvoiceAmendments
                .Where(a =>
                    a.DoctorId == doctorId &&
                    !a.IsApprovedByDoctor &&
                    !a.IsRejectedByDoctor &&
                    invoiceIdsForAmendments.Contains(a.InvoiceSubmissionId))
                .OrderByDescending(a => a.CreatedAt)
                .ToList()
                .GroupBy(a => a.InvoiceSubmissionId)
                .ToDictionary(g => g.Key, g => g.First());

            // Latest APPROVED edit per invoice — kept on the row after approval so the doctor still
            // sees "Edited old -> new" (VISIT_FEE_BREAKDOWN_SPEC.md). One batched query, no per-row load.
            var lastApprovedEditByInvoiceId = _db.InvoiceAmendments
                .Where(a =>
                    a.DoctorId == doctorId &&
                    a.AmendmentType == "Edit" &&
                    a.IsApprovedByDoctor &&
                    invoiceIdsForAmendments.Contains(a.InvoiceSubmissionId))
                .OrderByDescending(a => a.CreatedAt)
                .ToList()
                .GroupBy(a => a.InvoiceSubmissionId)
                .ToDictionary(g => g.Key, g => g.First());

            // InvoiceSubmissionId -> PAAssignment.Id — the real FK link (PAAssignment.InvoiceSubmissionId,
            // written at assignment-create/reassign time, see VaccineAPI staging a6fd23e). Lets the doctor
            // delete an assignment (and cascade its invoice/schedules) directly from an Invoice/amendment
            // row WITHOUT guessing via (ChildId, PaId) — that guess picks the most-recently-created
            // assignment for the pair, which can be a different, unrelated assignment than the one that
            // actually owns this invoice if the same child was ever assigned to the same PA more than once.
            var assignmentByInvoiceId = _db.PAAssignments
                .Where(a => a.DoctorId == doctorId && a.InvoiceSubmissionId.HasValue)
                .Select(a => new { a.Id, InvoiceSubmissionId = a.InvoiceSubmissionId!.Value, a.AssignedAt })
                .ToList()
                .GroupBy(a => a.InvoiceSubmissionId)
                .ToDictionary(g => g.Key, g => g.First());

            // Which invoices actually have a schedule given by a Manager, and which have one
            // given by a PA — computed once, per-invoice, so the label prefix below is always
            // live rather than trusting SubmittedByLabel's prefix, which the same reassignment
            // bug can desync just as easily as the PA name in parentheses.
            //
            // GivenByManagerId absent does NOT mean "a doctor gave it" — that was the original
            // (buggy) assumption this code and DetermineSubmittedByLabel both made. Schedule has
            // a positive, reliably-stamped "a PA gave this" fact of its own (GivenByPaId, set on
            // every PA-side give) that neither ever consulted, so a PA who registered, gave, AND
            // invoiced entirely on their own — no doctor or manager involvement at all — got
            // mislabeled "Doctor/(PA Name)" instead of the PA-alone label they earned (confirmed
            // live 2026-09-26: OSAMA IMADI / HAIQA under PA Sapna). "Doctor" only applies when
            // NEITHER a PA nor a Manager gave it — the true doctor-personally-gave-it case.
            var invoiceIdsForLabel = invoices.Select(i => i.Id).ToList();
            var invoicesGivenByManager = _db.Schedules
                .Where(s => s.InvoiceSubmissionId.HasValue
                         && invoiceIdsForLabel.Contains(s.InvoiceSubmissionId.Value)
                         && s.GivenByManagerId.HasValue)
                .Select(s => s.InvoiceSubmissionId!.Value)
                .Distinct()
                .ToList();
            var givenByManagerSet = new HashSet<long>(invoicesGivenByManager);

            var invoicesGivenByPa = _db.Schedules
                .Where(s => s.InvoiceSubmissionId.HasValue
                         && invoiceIdsForLabel.Contains(s.InvoiceSubmissionId.Value)
                         && s.GivenByPaId.HasValue)
                .Select(s => s.InvoiceSubmissionId!.Value)
                .Distinct()
                .ToList();
            var givenByPaSet = new HashSet<long>(invoicesGivenByPa);

            // Growth flag (GROWTH_FLAG_SPEC.md) — display only, never touches money. PA-given, given,
            // non-disease, regular-child doses on or after Growth:FlagFromDate. One batched query.
            // Deleted patients have no Child row, so they drop out of the join and never flag.
            var growthFrom = GrowthRules.FlagFromDate(_config);
            var growthByInvoice = new Dictionary<long, (int Total, int Missing, int NotMeasured, string MissingNames, string TickBy, string TickAt)>();
            if (growthFrom.HasValue && invoiceIdsForLabel.Count > 0)
            {
                var growthDoses = _db.Schedules
                    .Where(s => s.InvoiceSubmissionId.HasValue
                             && invoiceIdsForLabel.Contains(s.InvoiceSubmissionId.Value)
                             && s.GivenByPaId.HasValue
                             && s.IsDone
                             && s.IsDisease != true
                             && s.IsSkip != true
                             && !s.Due2EPI
                             && s.GivenDate.HasValue && s.GivenDate.Value >= growthFrom.Value
                             && s.Child.Type.ToLower() == "regular")
                    .Select(s => new
                    {
                        InvoiceId = s.InvoiceSubmissionId.Value,
                        s.ChildId, s.Weight, s.Height, s.Circle, s.GrowthNotMeasured, s.GivenDate,
                        DoseName = s.Dose.Name,
                        Dob = s.Child.DOB
                    })
                    .ToList();

                var nmChildIds = growthDoses.Where(d => d.GrowthNotMeasured).Select(d => d.ChildId).Distinct().ToList();
                var tickByChild = nmChildIds.Count == 0
                    ? new Dictionary<long, (string By, string At)>()
                    : _db.PaActivityLogs
                        .Where(l => l.ActionCode == GrowthRules.NotMeasuredActionCode
                                 && !l.IsReversal
                                 && l.PatientId.HasValue && nmChildIds.Contains(l.PatientId.Value))
                        .Select(l => new { l.PatientId, l.PaId, l.ActionDate })
                        .ToList()
                        .GroupBy(l => l.PatientId.Value)
                        .ToDictionary(
                            g => g.Key,
                            g =>
                            {
                                var latest = g.OrderByDescending(x => x.ActionDate).First();
                                return (latest.PaId.HasValue && paNames.ContainsKey(latest.PaId.Value) ? paNames[latest.PaId.Value] : "",
                                        Pkt.Iso(latest.ActionDate));
                            });

                foreach (var g in growthDoses.GroupBy(d => d.InvoiceId))
                {
                    var hasGrowth = g.Select(d => new
                    {
                        d,
                        Has = GrowthRules.HasGrowth(d.Weight, d.Height, d.Circle, d.Dob, d.GivenDate.Value)
                    }).ToList();
                    var missing = hasGrowth.Where(x => !x.Has && !x.d.GrowthNotMeasured).Select(x => x.d.DoseName).ToList();
                    var notMeasured = hasGrowth.Where(x => !x.Has && x.d.GrowthNotMeasured).ToList();
                    var tick = notMeasured.Select(x => x.d.ChildId).FirstOrDefault();
                    var tickInfo = notMeasured.Count > 0 && tickByChild.ContainsKey(tick) ? tickByChild[tick] : ("", (string)null);
                    growthByInvoice[g.Key] = (g.Count(), missing.Count, notMeasured.Count, string.Join(", ", missing), tickInfo.Item1, tickInfo.Item2);
                }
            }

            // Invoices that have a PA's undecided "ungive after payment" request whose dose is STILL not given:
            // the money has no vaccine behind it until the doctor decides, so the row is flagged and Confirm
            // is blocked. A request whose dose was given again is stale and is NOT flagged here (it shows,
            // marked stale, in Pending Reversal Approvals).
            var ungivePendingByInvoice = new Dictionary<long, long>();
            foreach (var ul in PaDoctor.ForDoctor(_db, UngiveReversalGuard.Pending(_db), doctorId)
                         .Where(l => l.ActionCode == UngiveReversalGuard.Code).ToList())
            {
                var up = UngiveReversalGuard.ParseNotes(ul.Notes);
                if (up.InvoiceId <= 0 || up.ScheduleId <= 0 || ungivePendingByInvoice.ContainsKey(up.InvoiceId)) continue;
                var upGiven = _db.Schedules.Where(s => s.Id == up.ScheduleId).Select(s => s.IsDone).FirstOrDefault();
                if (!upGiven) ungivePendingByInvoice[up.InvoiceId] = ul.Id;
            }

            // Brands given on each invoice ("Hexaxim, Rotarix"), distinct, in the order given. Sent as
            // Vaccines: VacDoc's panel and VC Doctor's cards already read that field (it was never filled).
            var brandsByInvoice = new Dictionary<long, string>();
            if (invoiceIdsForLabel.Count > 0)
            {
                var givenBrands = _db.Schedules
                    .Where(s => s.InvoiceSubmissionId.HasValue
                             && invoiceIdsForLabel.Contains(s.InvoiceSubmissionId.Value)
                             && s.IsDone
                             && s.BrandId.HasValue)
                    .Select(s => new { InvoiceId = s.InvoiceSubmissionId.Value, s.BrandId, s.GivenDate, s.Id })
                    .ToList();
                var givenBrandIds = givenBrands.Select(b => b.BrandId.Value).Distinct().ToList();
                var givenBrandNames = _db.Brands.Where(b => givenBrandIds.Contains(b.Id))
                    .Select(b => new { b.Id, b.Name }).ToList()
                    .ToDictionary(b => b.Id, b => (b.Name ?? "").Trim());
                foreach (var g in givenBrands.GroupBy(b => b.InvoiceId))
                {
                    brandsByInvoice[g.Key] = string.Join(", ", g.OrderBy(b => b.GivenDate).ThenBy(b => b.Id)
                        .Select(b => givenBrandNames.TryGetValue(b.BrandId.Value, out var n) ? n : "")
                        .Where(n => n.Length > 0).Distinct());
                }
            }

            var invoiceRows = invoices.Select(i =>
            {
                pendingAmendmentByInvoiceId.TryGetValue(i.Id, out var pending);
                lastApprovedEditByInvoiceId.TryGetValue(i.Id, out var lastEdit);
                var rowAmount = (i.TotalAmount <= 0 && pending != null) ? pending.OldAmount : i.TotalAmount;

                // Live label: current PaId's name, current Manager/PA-alone/Doctor prefix — this
                // is what fixes both the "reassigned but still shows the old PA's name" bug (row
                // correctly filters under the new PA, but the old cached SubmittedByLabel string,
                // baked in once at invoice-creation time, never got updated to match) and the
                // "PA did everything solo but still shows Doctor/" bug (see the comment above
                // givenByPaSet). The one exception is the 2026-08-28 historical backfill's
                // sentinel label, which isn't a real PA-attributed transaction and must pass
                // through as-is rather than being overwritten with a fabricated label.
                string livePaName;
                if (i.SubmittedByLabel == "Historical Backfill")
                {
                    livePaName = i.SubmittedByLabel;
                }
                else
                {
                    string currentPaName = paNames.ContainsKey(i.PaId.Value) ? paNames[i.PaId.Value] : "";
                    livePaName = givenByManagerSet.Contains(i.Id)
                        ? "Manager/(" + currentPaName + ")"
                        : givenByPaSet.Contains(i.Id)
                            ? "(" + currentPaName + ")"
                            : "Doctor/(" + currentPaName + ")";
                }

                return new
                {
                    RowType             = "Invoice",
                    InvoiceSubmissionId = i.Id,
                    ScheduleId          = i.Id,
                    // Set only when a PA/Manager edit or ungive is awaiting this doctor's
                    // approval — lets the frontend swap Confirm for Approve/Reject on THIS
                    // same row instead of rendering the amendment as a second list entry.
                    AmendmentId         = pending != null ? (long?)pending.Id : null,
                    AssignmentId        = assignmentByInvoiceId.ContainsKey(i.Id) ? (long?)assignmentByInvoiceId[i.Id].Id : (long?)null,
                    SortKey             = pending != null ? pending.CreatedAt : i.SubmittedAt,
                    Date                = i.InvoiceDate.ToString("yyyy-MM-dd"),
                    // When the PA entered the invoice (PKT-aware ISO). IsBackDated = the visit date is at
                    // least a day before the entry date; OutsidePeriod = shown only because it is unconfirmed.
                    EnteredAt           = Pkt.Iso(i.SubmittedAt),
                    IsBackDated         = i.InvoiceDate.Date < i.SubmittedAt.AddHours(Pkt.OffsetHours).Date,
                    OutsidePeriod       = !InPeriod(i),
                    AssignedAt          = assignmentByInvoiceId.ContainsKey(i.Id) ? Pkt.Iso(assignmentByInvoiceId[i.Id].AssignedAt) : (string)null,
                    ChildType           = childTypes.ContainsKey(i.ChildId) ? childTypes[i.ChildId] : "",
                    PatientName         = childNames.ContainsKey(i.ChildId) ? childNames[i.ChildId]
                                          : (deletedSnapshots.ContainsKey(i.ChildId) ? deletedSnapshots[i.ChildId].Name : ""),
                    Vaccines            = brandsByInvoice.ContainsKey(i.Id) ? brandsByInvoice[i.Id] : "",
                    PatientDeleted      = !childNames.ContainsKey(i.ChildId),
                    PatientDeletedAt    = (!childNames.ContainsKey(i.ChildId) && deletedSnapshots.ContainsKey(i.ChildId))
                                          ? Pkt.Iso(deletedSnapshots[i.ChildId].At) : (string)null,
                    // i.TotalAmount can be 0/stale on an invoice that only landed here via the
                    // orphan-rescue above (its own TotalAmount>0 check is what excluded it) — the
                    // pending amendment's OldAmount is the real pre-edit total to show in that case.
                    Amount              = rowAmount,
                    // Breakdown: vaccines + visit fee = total. NoVisitFee is a warning only (never blocks Confirm).
                    ConsultationFee     = i.ConsultationFee,
                    VaccineAmount       = Math.Max(0m, rowAmount - i.ConsultationFee),
                    NoVisitFee          = i.ConsultationFee <= 0 && i.SubmittedByLabel != "Historical Backfill",
                    LastEditOld         = lastEdit != null ? (decimal?)lastEdit.OldAmount : null,
                    LastEditNew         = lastEdit != null ? (decimal?)lastEdit.NewAmount : null,
                    LastEditBy          = lastEdit == null ? (string)null : (lastEdit.PaId.HasValue ? "PA" : lastEdit.ManagerId.HasValue ? "Manager" : "Doctor"),
                    LastEditAt          = lastEdit != null ? Pkt.Iso(lastEdit.CreatedAt) : (string)null,
                    PaymentMode         = i.PaymentMode ?? "",
                    IsConfirmed         = i.IsConfirmedByDoctor,
                    ConfirmedAt         = i.ConfirmedAt.HasValue ? Pkt.Iso(i.ConfirmedAt.Value) : (string)null,
                    InvoiceStatus       = i.InvoiceStatus,
                    HasPendingAmendment = i.HasPendingAmendment,
                    HasUngivePending    = ungivePendingByInvoice.ContainsKey(i.Id),
                    UngivePendingLogId  = ungivePendingByInvoice.ContainsKey(i.Id) ? (long?)ungivePendingByInvoice[i.Id] : null,
                    PendingAmendmentType = pending != null ? (pending.AmendmentType == "Ungive" ? "UngiveReversal" : "EditReversal") : (string)null,
                    PendingHandover     = i.PendingHandover,
                    HandoverDoneAt      = i.HandoverDoneAt.HasValue ? Pkt.Iso(i.HandoverDoneAt.Value) : (string)null,
                    PaId                = i.PaId.Value,
                    PaName              = livePaName,
                    ClinicId            = i.ClinicId ?? 0,
                    ClinicName          = (i.ClinicId.HasValue && clinicNames.ContainsKey(i.ClinicId.Value)) ? clinicNames[i.ClinicId.Value] : "",
                    OldAmount           = pending != null ? (decimal?)pending.OldAmount : null,
                    NewAmount           = pending != null ? (decimal?)pending.NewAmount : null,
                    GrowthTotal             = growthByInvoice.ContainsKey(i.Id) ? growthByInvoice[i.Id].Total : 0,
                    GrowthMissing           = growthByInvoice.ContainsKey(i.Id) ? growthByInvoice[i.Id].Missing : 0,
                    GrowthNotMeasured       = growthByInvoice.ContainsKey(i.Id) ? growthByInvoice[i.Id].NotMeasured : 0,
                    GrowthMissingVaccines   = growthByInvoice.ContainsKey(i.Id) ? growthByInvoice[i.Id].MissingNames : "",
                    GrowthNotMeasuredBy     = growthByInvoice.ContainsKey(i.Id) ? growthByInvoice[i.Id].TickBy : "",
                    GrowthNotMeasuredAt     = growthByInvoice.ContainsKey(i.Id) ? growthByInvoice[i.Id].TickAt : (string)null
                };
            });

            // --- Part 0: Assignments with no invoice yet — informational "Awaiting Invoice" rows ---
            // Lets the doctor see a row the moment they assign a PA, before any invoice exists.
            var assignQuery = _db.PAAssignments
                .Where(a =>
                    a.DoctorId == doctorId &&
                    !a.IsCancelled &&
                    // A cash-confirmed assignment is closed: it is never "awaiting" an invoice, even when its
                    // dose lost the link to the confirmed invoice (live case: Hakeem Ullah, 19 Nov 2026).
                    !a.IsCashConfirmedByDoctor &&
                    (a.ClinicId == null || clinicIds.Contains(a.ClinicId.Value)));

            if (clinicId.HasValue) assignQuery = assignQuery.Where(a => a.ClinicId == clinicId.Value);
            if (paId.HasValue)     assignQuery = assignQuery.Where(a => a.PersonalAssistantId == paId.Value);
            if (from.HasValue)     assignQuery = assignQuery.Where(a => a.AssignedAt.AddHours(Pkt.OffsetHours).Date >= from.Value);
            if (to.HasValue)       assignQuery = assignQuery.Where(a => a.AssignedAt.AddHours(Pkt.OffsetHours).Date < to.Value);

            var assignments = assignQuery.OrderByDescending(a => a.AssignedAt).ToList();

            // An assignment "already has an invoice" if the same child+PA pair has ANY invoice —
            // no date component. A day-keyed dedup (ChildId, PaId, Day) was tried and proven broken
            // by live data: a PA's assignment can be dated a day apart from its already-downloaded
            // invoice (e.g. invoicing a prior day's visit), which no per-day key can bridge. The
            // simpler (ChildId, PaId) key is correct because an assignment+invoice pair for the same
            // child+PA virtually never coexists with an UNRELATED second pending assignment for that
            // same pair on a different day in this flow.
            //
            // Built from a query that does NOT carry `invoices`' `TotalAmount > 0` display filter —
            // a real invoice downloaded with a zero amount must still suppress its placeholder row.
            // Cancelled/voided invoices must NOT count here — otherwise voiding a phantom invoice
            // (e.g. the 2026-09-16 duplicate cleanup) would permanently suppress a legitimate future
            // "Awaiting Invoice" row for that same child+PA pair.
            var invoicedPairsQuery = _db.InvoiceSubmissions
                .Where(i =>
                    i.PaId.HasValue &&
                    i.DoctorId == doctorId &&
                    i.InvoiceStatus != "Cancelled" &&
                    (i.ClinicId == null || clinicIds.Contains(i.ClinicId.Value)));
            if (clinicId.HasValue) invoicedPairsQuery = invoicedPairsQuery.Where(i => i.ClinicId == clinicId.Value);
            if (paId.HasValue)     invoicedPairsQuery = invoicedPairsQuery.Where(i => i.PaId == paId.Value);

            var invoicedPairRows = invoicedPairsQuery
                .Select(i => new { i.ChildId, i.PaId, i.TotalAmount, i.HasPendingAmendment })
                .ToList();

            // Pairs whose invoice actually renders as an Invoice row above (total > 0, or carrying
            // a pending amendment) — these suppress the placeholder, as before.
            var invoicedPairs = new HashSet<(long ChildId, long PaId)>(
                invoicedPairRows
                    .Where(i => i.TotalAmount > 0 || i.HasPendingAmendment)
                    .Select(i => (i.ChildId, i.PaId.Value)));

            // Pairs whose ONLY invoices have a zero total: the Invoice list hides these, so they
            // suppress the placeholder only if nothing was actually given-and-uncollected. A PA
            // who gave a dose and submitted a 0 invoice (live 2026-10-13/14: FAISAL ISHFAQ,
            // MUHAMMAD HAROON) otherwise vanished from reconciliation entirely.
            var zeroInvoicePairs = new HashSet<(long ChildId, long PaId)>(
                invoicedPairRows
                    .Where(i => !(i.TotalAmount > 0 || i.HasPendingAmendment))
                    .Select(i => (i.ChildId, i.PaId.Value)));

            // Every assignment is its own entity: whether one is "invoiced" is decided by the
            // invoices on ITS OWN pinned doses, not by any invoice for the same (child, PA) pair
            // (which hid the Awaiting Invoice row of a second assignment once the first was
            // invoiced). Assignments with no pins (legacy rows) keep the (child, PA) pair rule.
            var allAsgIds = assignments.Select(a => a.Id).ToList();
            var pinnedAsgIds = new HashSet<long>(
                _db.PAAssignmentSchedules.Where(l => allAsgIds.Contains(l.AssignmentId))
                    .Select(l => l.AssignmentId).Distinct().ToList());
            var pinInvoiceRows = (from l in _db.PAAssignmentSchedules
                                  where allAsgIds.Contains(l.AssignmentId)
                                  join sc in _db.Schedules on l.ScheduleId equals sc.Id
                                  where sc.InvoiceSubmissionId != null
                                  join inv in _db.InvoiceSubmissions on sc.InvoiceSubmissionId equals inv.Id
                                  where inv.InvoiceStatus != "Cancelled"
                                  select new { l.AssignmentId, inv.TotalAmount, inv.HasPendingAmendment }).ToList();
            var invoicedAsgIds = new HashSet<long>(
                pinInvoiceRows.Where(r => r.TotalAmount > 0 || r.HasPendingAmendment).Select(r => r.AssignmentId));
            var zeroInvoiceAsgIds = new HashSet<long>(
                pinInvoiceRows.Where(r => !(r.TotalAmount > 0 || r.HasPendingAmendment)).Select(r => r.AssignmentId));
            Func<PAAssignment, bool> isInvoiced = a => pinnedAsgIds.Contains(a.Id)
                ? invoicedAsgIds.Contains(a.Id)
                : invoicedPairs.Contains((a.ChildId, a.PersonalAssistantId));
            Func<PAAssignment, bool> hasZeroInvoice = a => pinnedAsgIds.Contains(a.Id)
                ? zeroInvoiceAsgIds.Contains(a.Id)
                : zeroInvoicePairs.Contains((a.ChildId, a.PersonalAssistantId));

            var zeroPairAssignmentIds = assignments
                .Where(a => !isInvoiced(a) && hasZeroInvoice(a))
                .Select(a => a.Id)
                .ToList();
            var zeroPairUnbilledAssignmentIds = new HashSet<long>(
                _db.PAAssignmentSchedules
                    .Where(l => zeroPairAssignmentIds.Contains(l.AssignmentId))
                    .Join(_db.Schedules, l => l.ScheduleId, s => s.Id, (l, s) => new { l.AssignmentId, s.IsDone, s.IsPaymentCollected })
                    .Where(x => x.IsDone && !x.IsPaymentCollected)
                    .Select(x => x.AssignmentId)
                    .Distinct()
                    .ToList());

            var pendingAssignments = assignments
                .Where(a => !isInvoiced(a))
                .Where(a => !hasZeroInvoice(a)
                         || zeroPairUnbilledAssignmentIds.Contains(a.Id))
                .ToList();

            var pendingChildIds = pendingAssignments.Select(a => a.ChildId).Distinct().ToList();
            var pendingChildNames = _db.Childs
                .Where(c => pendingChildIds.Contains(c.Id))
                .ToDictionary(c => c.Id, c => c.Name ?? "");
            var pendingChildTypes = ChildTypes(pendingChildIds);

            var pendingDeletedSnapshots = VaccineAPI.Services.PatientDeleteService.Snapshots(
                _db, pendingChildIds.Where(id => !pendingChildNames.ContainsKey(id)).ToList());

            // Surfaces a PA-initiated visit where cash was already collected with no invoice
            // downloaded yet — closes the embezzlement-risk window where a PA could give a
            // vaccine, take payment, and simply never invoice it. Reuses PAAssignmentSchedule
            // (single source of truth for "which Schedule rows belong to this assignment",
            // from the schedule-scoping redesign) — exact FK join, no date-window guessing.
            // Amount/Mode still render as "—" per the existing AwaitingInvoice convention; this
            // flag only changes urgency styling, not the displayed figures.
            var pendingAssignmentIds = pendingAssignments.Select(a => a.Id).ToList();
            var assignmentsWithUnbilledPayment = new HashSet<long>(
                _db.PAAssignmentSchedules
                    .Where(l => pendingAssignmentIds.Contains(l.AssignmentId))
                    .Join(_db.Schedules, l => l.ScheduleId, s => s.Id, (l, s) => new { l.AssignmentId, s.IsDone, s.IsPaymentCollected })
                    .Where(x => x.IsDone && x.IsPaymentCollected)
                    .Select(x => x.AssignmentId)
                    .Distinct()
                    .ToList());

            // Record-only flag per pending assignment (PaOwnership.SkipsPaOwnership on EVERY pinned dose,
            // all given). Bulk-loaded: one query for all pending assignments, no per-row lookups.
            var pendingDoseRows = (from l in _db.PAAssignmentSchedules
                                   where pendingAssignmentIds.Contains(l.AssignmentId)
                                   join sc in _db.Schedules on l.ScheduleId equals sc.Id
                                   select new { l.AssignmentId, Sched = sc }).ToList();
            var recordOnlyAsgIds = new HashSet<long>(
                pendingDoseRows.GroupBy(x => x.AssignmentId)
                    .Where(g => g.All(x => x.Sched.IsDone && VaccineAPI.Services.PaOwnership.SkipsPaOwnership(x.Sched)))
                    .Select(g => g.Key));
            var recordDoseIds = pendingDoseRows.Where(x => recordOnlyAsgIds.Contains(x.AssignmentId))
                .Select(x => x.Sched.DoseId).Distinct().ToList();
            var recordDoseNameById = _db.Doses.Where(d => recordDoseIds.Contains(d.Id))
                .ToDictionary(d => d.Id, d => d.Name ?? "");
            var recordDoseNames = pendingDoseRows
                .Where(x => recordOnlyAsgIds.Contains(x.AssignmentId))
                .GroupBy(x => x.AssignmentId)
                .ToDictionary(g => g.Key, g => g.Select(x => new
                {
                    Name = recordDoseNameById.ContainsKey(x.Sched.DoseId) ? recordDoseNameById[x.Sched.DoseId] : "",
                    GivenDate = x.Sched.GivenDate.HasValue ? x.Sched.GivenDate.Value.ToString("yyyy-MM-dd") : (string)null
                }).ToList());

            var awaitingInvoiceRows = pendingAssignments.Select(a => new
            {
                RowType             = "AwaitingInvoice",
                InvoiceSubmissionId = (long?)null,
                ScheduleId          = a.Id,
                AmendmentId         = (long?)null,
                AssignmentId        = (long?)a.Id,
                SortKey             = a.AssignedAt,
                Date                = a.AssignedAt.AddHours(Pkt.OffsetHours).ToString("yyyy-MM-dd"),
                AssignedAt          = Pkt.Iso(a.AssignedAt),
                ChildType           = pendingChildTypes.ContainsKey(a.ChildId) ? pendingChildTypes[a.ChildId] : "",
                PatientName         = pendingChildNames.ContainsKey(a.ChildId) ? pendingChildNames[a.ChildId]
                                      : (pendingDeletedSnapshots.ContainsKey(a.ChildId) ? pendingDeletedSnapshots[a.ChildId].Name : ""),
                PatientDeleted      = !pendingChildNames.ContainsKey(a.ChildId),
                Amount              = 0m,
                PaymentMode         = "",
                IsConfirmed         = false,
                ConfirmedAt         = (string)null,
                InvoiceStatus       = (string)null,
                HasPendingAmendment = false,
                PendingHandover     = false,
                HasUnbilledPayment  = assignmentsWithUnbilledPayment.Contains(a.Id),
                // Record-only (no invoice, no brand, no fee, OHF): shows Approve, not Confirm. An approval
                // only counts while the row is still record-only; money appearing later voids it.
                IsRecordOnly        = recordOnlyAsgIds.Contains(a.Id),
                RecordApproved      = a.RecordApprovedAt.HasValue && recordOnlyAsgIds.Contains(a.Id),
                RecordApprovedAt    = (a.RecordApprovedAt.HasValue && recordOnlyAsgIds.Contains(a.Id)) ? Pkt.Iso(a.RecordApprovedAt.Value) : (string)null,
                RecordDoses         = recordDoseNames.ContainsKey(a.Id) ? recordDoseNames[a.Id].Cast<object>().ToList() : new List<object>(),
                PaId                = a.PersonalAssistantId,
                // Doctor never assigned this PA — the system auto-created the assignment
                // because the PA gave a dose on their own initiative (EnsurePAAssignment in
                // ScheduleController.cs). Don't imply doctor/manager involvement that didn't happen.
                // Otherwise, whoever created the assignment (Doctor or Manager) is credited —
                // CreatedByManagerId is only set on the Manager-initiated Create() path.
                PaName              = a.IsAutoCreated
                    ? (paNames.ContainsKey(a.PersonalAssistantId) ? paNames[a.PersonalAssistantId] : "PA")
                    : a.CreatedByManagerId.HasValue
                        ? "Manager/(" + (managerNames.ContainsKey(a.CreatedByManagerId.Value) ? managerNames[a.CreatedByManagerId.Value] : "") + ")"
                        : "Doctor/(" + (paNames.ContainsKey(a.PersonalAssistantId) ? paNames[a.PersonalAssistantId] : "PA") + ")",
                ClinicId            = a.ClinicId ?? 0,
                ClinicName          = (a.ClinicId.HasValue && clinicNames.ContainsKey(a.ClinicId.Value)) ? clinicNames[a.ClinicId.Value] : "",
                OldAmount           = (decimal?)null,
                NewAmount           = (decimal?)null
            });

            // --- Part 2: Pending amendment rows (ungive / edit reversals) ---
            var amendQuery = _db.InvoiceAmendments
                .Include(a => a.InvoiceSubmission)
                .Where(a =>
                    a.DoctorId == doctorId &&
                    !a.IsApprovedByDoctor &&
                    !a.IsRejectedByDoctor);

            if (paId.HasValue) amendQuery = amendQuery.Where(a => a.PaId == paId.Value);
            if (from.HasValue) amendQuery = amendQuery.Where(a => a.CreatedAt.Date >= from.Value);
            if (to.HasValue)   amendQuery = amendQuery.Where(a => a.CreatedAt.Date < to.Value);

            // Exclude amendments already folded onto their parent Invoice row above — this
            // query is now only a fallback for the rare case where the parent invoice fell out
            // of `invoices` (e.g. a filtered-out clinic/PA, or TotalAmount dropped to 0 from an
            // already-approved prior amendment on the same invoice). Without this exclusion the
            // amendment would render twice: once folded into the Invoice row, once standalone.
            var foldedAmendmentIds = pendingAmendmentByInvoiceId.Values.Select(a => a.Id).ToHashSet();
            var amendments = amendQuery
                .ToList()
                .Where(a => !foldedAmendmentIds.Contains(a.Id))
                .OrderByDescending(a => a.CreatedAt)
                .ToList();

            var amendChildIds = amendments
                .Where(a => a.InvoiceSubmission != null)
                .Select(a => a.InvoiceSubmission.ChildId)
                .Distinct().ToList();
            var amendChildNames = _db.Childs
                .Where(c => amendChildIds.Contains(c.Id))
                .ToDictionary(c => c.Id, c => c.Name ?? "");
            var amendChildTypes = ChildTypes(amendChildIds);

            var amendmentRows = amendments.Select(a => new
            {
                RowType             = a.AmendmentType == "Ungive" ? "UngiveReversal" : "EditReversal",
                InvoiceSubmissionId = a.InvoiceSubmissionId,
                ScheduleId          = a.InvoiceSubmissionId,
                AmendmentId         = (long?)a.Id,
                AssignmentId        = assignmentByInvoiceId.ContainsKey(a.InvoiceSubmissionId)
                                        ? (long?)assignmentByInvoiceId[a.InvoiceSubmissionId].Id : (long?)null,
                SortKey             = a.CreatedAt,
                Date                = a.CreatedAt.ToString("yyyy-MM-dd"),
                AssignedAt          = assignmentByInvoiceId.ContainsKey(a.InvoiceSubmissionId)
                                        ? Pkt.Iso(assignmentByInvoiceId[a.InvoiceSubmissionId].AssignedAt) : (string)null,
                ChildType           = (a.InvoiceSubmission != null && amendChildTypes.ContainsKey(a.InvoiceSubmission.ChildId))
                                        ? amendChildTypes[a.InvoiceSubmission.ChildId] : "",
                PatientName         = (a.InvoiceSubmission != null && amendChildNames.ContainsKey(a.InvoiceSubmission.ChildId))
                                        ? amendChildNames[a.InvoiceSubmission.ChildId] : "",
                Amount              = a.OldAmount,
                PaymentMode         = (a.InvoiceSubmission != null ? a.InvoiceSubmission.PaymentMode : null) ?? "",
                IsConfirmed         = false,
                ConfirmedAt         = (string)null,
                InvoiceStatus       = a.AmendmentType == "Ungive" ? "UngiveReversal" : "EditReversal",
                HasPendingAmendment = true,
                PendingHandover     = false,
                PaId                = a.PaId,
                // A Manager-driven amendment (ManagerId set, PaId null) has no PA acting on
                // it directly — InvoiceAmendment doesn't itself carry which PA recorded
                // payment, so show "Manager" alone rather than guess a name.
                PaName              = a.ManagerId.HasValue
                    ? "Manager" + (managerNames.ContainsKey(a.ManagerId.Value) ? " (" + managerNames[a.ManagerId.Value] + ")" : "")
                    : (a.PaId.HasValue && paNames.ContainsKey(a.PaId.Value) ? paNames[a.PaId.Value] : ""),
                ClinicId            = (a.InvoiceSubmission != null && a.InvoiceSubmission.ClinicId.HasValue) ? a.InvoiceSubmission.ClinicId.Value : 0,
                ClinicName          = (a.InvoiceSubmission != null && a.InvoiceSubmission.ClinicId.HasValue && clinicNames.ContainsKey(a.InvoiceSubmission.ClinicId.Value))
                                        ? clinicNames[a.InvoiceSubmission.ClinicId.Value] : "",
                OldAmount           = (decimal?)a.OldAmount,
                NewAmount           = (decimal?)a.NewAmount
            });

            // --- Part 3: PA-assigned direct-sale rows ---
            // Visible as soon as the doctor assigns a PA — even before the PA
            // has recorded a payment mode. Pooled cash (no separate cash-in-hand
            // confirm — settled via PaCashHandover, same as Schedule.PaymentCollectorPaId cash).
            var dsQuery = _db.DirectSales
                .Where(d =>
                    d.PaymentCollectorPaId.HasValue &&
                    d.DoctorId == doctorId &&
                    clinicIds.Contains(d.ClinicId));

            if (clinicId.HasValue) dsQuery = dsQuery.Where(d => d.ClinicId == clinicId.Value);
            if (paId.HasValue)     dsQuery = dsQuery.Where(d => d.PaymentCollectorPaId == paId.Value);
            if (from.HasValue)     dsQuery = dsQuery.Where(d => d.SaleDate.Date >= from.Value);
            if (to.HasValue)       dsQuery = dsQuery.Where(d => d.SaleDate.Date < to.Value);

            var dsList = dsQuery.ToList();
            var dsBrandIds = dsList.Select(d => d.BrandId).Distinct().ToList();
            var dsBrandNames = _db.Brands.Where(b => dsBrandIds.Contains(b.Id))
                .Select(b => new { b.Id, b.Name }).ToList()
                .ToDictionary(b => b.Id, b => (b.Name ?? "").Trim());
            // "Hexaxim ×2, Rotarix": the bill's items, quantity shown when more than one.
            string SaleBrands(IEnumerable<Models.DirectSale> items) => string.Join(", ", items
                .OrderBy(x => x.Id)
                .GroupBy(x => x.BrandId)
                .Select(b => new { Name = dsBrandNames.TryGetValue(b.Key, out var n) ? n : "", Qty = b.Sum(x => x.Quantity) })
                .Where(b => b.Name.Length > 0)
                .Select(b => b.Qty > 1 ? $"{b.Name} ×{b.Qty}" : b.Name));

            var directSaleRows = dsList
                .GroupBy(d => d.SaleBillNo ?? $"id-{d.Id}")
                .Select(g =>
                {
                    var first = g.First();
                    return new
                    {
                        RowType             = "DirectSale",
                        InvoiceSubmissionId = (long?)null,
                        ScheduleId          = first.Id,
                        AmendmentId         = (long?)null,
                        AssignmentId        = (long?)null,
                        DirectSaleBillNo    = first.SaleBillNo,
                        SortKey             = first.SaleDate,
                        Date                = first.SaleDate.ToString("yyyy-MM-dd"),
                        ChildType           = "",
                        PatientName         = first.ClientName ?? "",
                        Vaccines            = SaleBrands(g),
                        Amount              = g.Sum(x => x.TotalSaleValue),
                        PaymentMode         = first.IsPaymentCollected ? (first.PaymentMode ?? "") : "",
                        IsConfirmed         = first.IsConfirmedByDoctor,
                        ConfirmedAt         = first.ConfirmedAt.HasValue ? Pkt.Iso(first.ConfirmedAt.Value) : (string)null,
                        InvoiceStatus       = (string)null,
                        HasPendingAmendment = false,
                        PendingHandover     = first.IsMarkedDoneByPA,
                        IsPaymentCollected  = first.IsPaymentCollected,
                        PaId                = first.PaymentCollectorPaId.Value,
                        PaName              = paNames.ContainsKey(first.PaymentCollectorPaId.Value) ? paNames[first.PaymentCollectorPaId.Value] : "",
                        ClinicId            = first.ClinicId,
                        ClinicName          = clinicNames.ContainsKey(first.ClinicId) ? clinicNames[first.ClinicId] : "",
                        OldAmount           = (decimal?)null,
                        NewAmount           = (decimal?)null
                    };
                });

            // Merge all row types and sort by SortKey (each row's own creation/assignment
            // timestamp) descending, so the most recently added row is always on top —
            // regardless of RowType. A fixed concatenation-by-type order was tried before
            // and left newly-added rows buried under older rows of a different type.
            var combined = invoiceRows.Cast<object>()
                .Concat(amendmentRows.Cast<object>())
                .Concat(directSaleRows.Cast<object>())
                .Concat(awaitingInvoiceRows.Cast<object>())
                .OrderByDescending(r => ((dynamic)r).SortKey)
                .ToList();

            return Ok(new { IsSuccess = true, ResponseData = combined });
        }

        // GET /api/PaCashHandover/my-reconciliation/{paId}?clinicId=X
        // PA's own view across all clinics (or one clinic if clinicId provided).
        [HttpGet("my-reconciliation/{paId}")]
        public IActionResult GetMyReconciliation(long paId, [FromQuery] long? clinicId = null)
        {
            var query = _db.InvoiceSubmissions
                .Where(i => i.PaId == paId && i.TotalAmount > 0 && i.InvoiceStatus != "Cancelled");

            if (clinicId.HasValue)
                query = query.Where(i => i.ClinicId == clinicId.Value);

            var invoices = query.OrderByDescending(i => i.InvoiceDate).ToList();

            var childIds = invoices.Select(i => i.ChildId).Distinct().ToList();
            var childNames = _db.Childs
                .Where(c => childIds.Contains(c.Id))
                .ToDictionary(c => c.Id, c => c.Name ?? "");

            // Rows list is the PA's "Completed" queue — only still-unresolved items belong here.
            // Once the doctor confirms (IsConfirmedByDoctor = true) or deletes the row entirely,
            // it must stop appearing; totals below still sum the full historical set so
            // TotalPending stays correct regardless of which rows are shown.
            var rows = invoices.Where(i => !i.IsConfirmedByDoctor).Select(i => new {
                RowType             = "Invoice",
                InvoiceSubmissionId = i.Id,
                ChildId             = i.ChildId,
                Date                = i.InvoiceDate.ToString("yyyy-MM-dd"),
                PatientName         = childNames.ContainsKey(i.ChildId) ? childNames[i.ChildId] : "",
                Amount              = i.TotalAmount,
                IsConfirmed         = i.IsConfirmedByDoctor,
                PendingHandover     = i.PendingHandover,
                HandoverDoneAt      = i.HandoverDoneAt.HasValue ? Pkt.Iso(i.HandoverDoneAt.Value) : (string)null,
                PaymentMode         = i.PaymentMode ?? "",
                DirectSaleBillNo    = (string)null
            }).ToList();

            // PA-collected direct-sale cash — pooled, never individually confirmed
            var dsQuery = _db.DirectSales
                .Where(d => d.PaymentCollectorPaId == paId && d.PaymentMode == "Cash" && d.IsPaymentApproved == true && d.IsPaymentCollected == true);

            if (clinicId.HasValue)
                dsQuery = dsQuery.Where(d => d.ClinicId == clinicId.Value);

            var directSales = dsQuery.OrderByDescending(d => d.SaleDate).ToList();

            var directSaleRows = directSales
                .Where(d => !d.IsConfirmedByDoctor)
                .GroupBy(d => d.SaleBillNo ?? $"id-{d.Id}")
                .Select(g => {
                    var first = g.First();
                    return new {
                        RowType             = "DirectSale",
                        InvoiceSubmissionId = (long?)null,
                        ChildId             = (long?)null,
                        Date                = first.SaleDate.ToString("yyyy-MM-dd"),
                        PatientName         = first.ClientName ?? "",
                        Amount              = g.Sum(x => x.TotalSaleValue),
                        IsConfirmed         = false,
                        DirectSaleBillNo    = first.SaleBillNo
                    };
                }).ToList();

            var totalCollected = invoices.Sum(i => i.TotalAmount) + directSales.Sum(d => d.TotalSaleValue);
            var totalConfirmed = invoices.Where(i => i.IsConfirmedByDoctor).Sum(i => i.TotalAmount);
            var adjustments    = _db.PaPayableAdjustments
                .Where(a => a.PaId == paId)
                .Sum(a => (decimal?)a.Amount) ?? 0;

            var allRows = rows.Cast<object>().Concat(directSaleRows.Cast<object>()).ToList();

            return Ok(new {
                IsSuccess    = true,
                ResponseData = new {
                    TotalCollected = totalCollected,
                    TotalConfirmed = totalConfirmed,
                    TotalPending   = totalCollected - totalConfirmed + adjustments,
                    Rows           = allRows
                }
            });
        }

        // Keep old route for backward compat with any existing callers
        [HttpGet("my-reconciliation/{paId}/{clinicId}")]
        public IActionResult GetMyReconciliationByClinic(long paId, long clinicId)
            => GetMyReconciliation(paId, clinicId);

        // POST /api/PaCashHandover/adjust
        // Doctor manually adjusts a PA's payable (positive = increase, negative = decrease)
        [HttpPost("adjust")]
        public IActionResult Adjust([FromBody] PaPayableAdjustmentDto dto)
        {
            if (dto.Amount == 0)
                return Ok(new { IsSuccess = false, Message = "Adjustment amount cannot be zero." });

            if (string.IsNullOrWhiteSpace(dto.Reason))
                return Ok(new { IsSuccess = false, Message = "Please provide a reason for the adjustment." });

            // This creates a new row rather than modifying an existing one, so there's no prior
            // owner to check against — instead verify the PA actually has access to a clinic
            // under this doctor, so an arbitrary caller can't inject an adjustment against a
            // PA/doctor pair with no real relationship.
            var paBelongsToDoctor = _db.PaAccess.Any(a =>
                a.PersonalAssistantId == dto.PaId &&
                _db.Clinics.Any(c => c.Id == a.ClinicId && c.DoctorId == dto.DoctorId));
            if (!paBelongsToDoctor)
                return Ok(new { IsSuccess = false, Message = "Not authorised to adjust this PA's payable." });

            _db.PaPayableAdjustments.Add(new PaPayableAdjustment
            {
                PaId       = dto.PaId,
                DoctorId   = dto.DoctorId,
                ClinicId   = dto.ClinicId,
                Amount     = dto.Amount,
                Reason     = dto.Reason.Trim(),
                AdjustedAt = DateTime.UtcNow
            });

            try { _db.SaveChanges(); }
            catch (Exception ex)
            {
                return Ok(new { IsSuccess = false, Message = ex.InnerException?.Message ?? ex.Message });
            }

            return Ok(new { IsSuccess = true });
        }
    }

    public class PaPayableAdjustmentDto
    {
        public long PaId { get; set; }
        public long DoctorId { get; set; }
        public long? ClinicId { get; set; }
        public decimal Amount { get; set; }
        public string Reason { get; set; } = "";
    }
}
