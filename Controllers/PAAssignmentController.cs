using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VaccineAPI.Models;

namespace VaccineAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
    [Owns(OwnerKind.Doctor, "doctorId")]
    [Owns(OwnerKind.Clinic, "clinicId", "OnlineClinicId")]
    [Owns(OwnerKind.Child, "childId")]
    [Owns(OwnerKind.Pa, "paId")]
    public class PAAssignmentController : ControllerBase
    {
        private readonly Context _db;
        private readonly VaccineAPI.Services.InventoryTransactionService _inventory;
        private readonly Microsoft.Extensions.Configuration.IConfiguration _config;

        public PAAssignmentController(Context db, VaccineAPI.Services.InventoryTransactionService inventory, Microsoft.Extensions.Configuration.IConfiguration config)
        {
            _db = db;
            _inventory = inventory;
            _config = config;
        }

        // One shared key for every magic-link token type in the app.
        private string LinkLoginSecret() => SigningKeys.Link(_config);

        // Verifies the caller is who they claim to be: userId/securityStamp must match a real
        // User row, and that row's SecurityStamp must equal the one issued at login (login and
        // validate-session already produce/check this same pair — this just applies it here too).
        // Every login page (loginpa, login) stores SecurityStamp locally right after auth, so any
        // caller with a valid session already has it on hand to send.
        private Task<bool> VerifyCaller(long? userId, string? securityStamp)
            => Task.FromResult(CallerGuard.VerifyCaller(_db, userId, securityStamp));

        // The caller is this assignment's own PA, proven by the login stamp (VerifyCaller). The stamp
        // survives API restarts; the token does not while prod has no fixed AuthTokenSecret.
        private async Task<bool> IsAssignmentPaCaller(PAAssignment a, long? userId, string? securityStamp)
        {
            if (!await VerifyCaller(userId, securityStamp)) return false;
            var paUserId = await _db.PersonalAssistant.Where(p => p.Id == a.PersonalAssistantId).Select(p => (long?)p.UserId).FirstOrDefaultAsync();
            return paUserId.HasValue && paUserId.Value == userId!.Value;
        }

        // PA cancel reasons (PA_CANCEL_REDESIGN_SPEC.md D2). "Family wants another day" moves the visit
        // (pa-move) instead of cancelling it, so it has no code here.
        private static string? CancelReasonLabel(string? code) => code switch
        {
            "CANT_REACH" => "Can't reach the family",
            "NOT_AVAILABLE" => "I'm not available",
            "OTHER" => "Other",
            _ => null
        };

        // GET /api/PAAssignment/pa/{paId}
        [HttpGet("pa/{paId}")]
        public async Task<IActionResult> GetByPA(long paId, [FromQuery] long? userId, [FromQuery] string? securityStamp)
        {
            var pa = await _db.PersonalAssistant.FindAsync(paId);
            if (pa == null)
                return Ok(new { IsSuccess = false, Message = "Personal Assistant not found." });

            if (!await VerifyCaller(userId, securityStamp) || userId!.Value != pa.UserId)
                return Ok(new { IsSuccess = false, Message = "Not authorised to view this Personal Assistant's assignments." });

            // Fetch raw assignments first — avoid EF Join+Where MySQL column misattribution bug.
            // Was filtered on !IsCompleted, which dropped a row the instant the PA marked it done
            // — before the doctor ever confirmed cash handover, so a PA lost visibility on money
            // she was still accountable for. Now stays visible through IsCompleted and only drops
            // once IsCashConfirmedByDoctor, matching GetForDoctor's own "CashConfirmed" cutoff.
            var rawAssignments = await _db.PAAssignments
                .Where(a => a.PersonalAssistantId == paId && !a.IsCashConfirmedByDoctor && !a.IsCancelled)
                .ToListAsync();

            var childIds = rawAssignments.Select(a => a.ChildId).Distinct().ToList();
            var children = childIds.Any()
                ? await _db.Childs.Include(c => c.User).Where(c => childIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id)
                : new Dictionary<long, VaccineAPI.Models.Child>();

            // Look up each assignment's linked invoice directly via the InvoiceSubmissionId FK —
            // no date/PaId guessing. The FK is written once, at the moment the link is actually
            // known (PAAssignmentController.Create or ScheduleController's
            // SyncInvoicePaToActiveAssignment), so reading it here is exact: it can never surface
            // — or steal — a different PA's unrelated invoice for the same child.
            var invoiceIds = rawAssignments
                .Select(a => a.InvoiceSubmissionId)
                .Where(id => id.HasValue)
                .Select(id => id.GetValueOrDefault())
                .Distinct().ToList();
            var invoices = invoiceIds.Any()
                ? await _db.InvoiceSubmissions.Where(i => invoiceIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id)
                : new Dictionary<long, InvoiceSubmission>();

            // Booking.Comments (parent) / DoctorComment for assignments that originated from
            // a booking — read-only reference for the PA, same fields already shown together
            // on the doctor's own Bookings page.
            var bookingIds = rawAssignments
                .Select(a => a.BookingId)
                .Where(id => id.HasValue)
                .Select(id => id.GetValueOrDefault())
                .Distinct().ToList();
            var bookings = bookingIds.Any()
                ? await _db.Bookings.Where(b => bookingIds.Contains(b.Id)).ToDictionaryAsync(b => b.Id)
                : new Dictionary<long, Booking>();

            var rawAssignmentIds = rawAssignments.Select(a => a.Id).ToList();
            var pendingRefusalAssignmentIds = new HashSet<long>(
                await _db.VaccineRefusals
                    .Where(r => r.Status == "Pending" && rawAssignmentIds.Contains(r.AssignmentId))
                    .Select(r => r.AssignmentId)
                    .ToListAsync());

            // "Moved · family asked" (PA_CANCEL_REDESIGN_SPEC.md §3.5): the latest PA move of each assignment,
            // from the audit log in one query. The label shows only while the visit is still on that date,
            // so a later doctor date change clears it.
            var movedTo = new Dictionary<long, DateTime>();
            var movedKidIds = rawAssignments.Select(x => (long?)x.ChildId).Distinct().ToList();
            var moveLogs = await _db.PaActivityLogs
                .Where(l => l.ActionCode == "AsgVisitMovedByPa" && movedKidIds.Contains(l.PatientId))
                .OrderBy(l => l.Id)
                .Select(l => l.Notes)
                .ToListAsync();
            foreach (var n in moveLogs)
            {
                try
                {
                    var j = Newtonsoft.Json.Linq.JObject.Parse(n ?? "{}");
                    var asgId = (long?)j["assignmentId"];
                    var to = (DateTime?)j["data"]?["to"];
                    if (asgId.HasValue && to.HasValue) movedTo[asgId.Value] = to.Value.Date;
                }
                catch { }
            }

            // PA Daily Route: stop numbers for this PA's scheduled visits, ranked per date at read time.
            var stopNumbers = VaccineAPI.Services.VisitStatus.Compute(
                rawAssignments.Where(x => x.IsScheduledVisit).Select(x => new VaccineAPI.Services.VisitStatus.Stop
                {
                    Id = x.Id, PersonalAssistantId = x.PersonalAssistantId, TargetDate = x.TargetDate, WindowStart = x.WindowStart,
                    WindowMinutes = x.WindowMinutes, VisitOrder = x.VisitOrder, AssignedAt = x.AssignedAt
                }), Pkt.Today(), 0).ToDictionary(r => r.Id, r => r.StopNumber);

            // Enrich each assignment with child info, schedules, and invoice
            var result = rawAssignments.Select(a =>
            {
                var child = children.ContainsKey(a.ChildId) ? children[a.ChildId] : null;

                // PAAssignmentSchedule is the single source of truth for "which Schedule rows
                // does this assignment cover" — no ChildId/date/PaymentCollectorPaId inference.
                // Not filtered to IsDone == true: a schedule can be pinned here before the PA
                // has actually given it yet (assign-time auto-include of undone doses).
                var scheduleIds = _db.PAAssignmentSchedules
                    .Where(l => l.AssignmentId == a.Id)
                    .Select(l => l.ScheduleId);

                var schedules = _db.Schedules
                    .Where(s => scheduleIds.Contains(s.Id))
                    .Join(_db.Doses,
                        s => s.DoseId,
                        d => d.Id,
                        (s, d) => new
                        {
                            s.Id,
                            DoseName           = d.Name,
                            s.Date,
                            s.IsDone,
                            s.IsPaymentCollected,
                            s.Amount,
                            s.Weight,
                            s.Height,
                            s.Circle,
                            s.GrowthNotMeasured,
                            s.IsDisease,
                            s.PaymentCollectorPaId,
                            s.GivenByPaId
                        })
                    .ToList();

                var invoice = a.InvoiceSubmissionId.HasValue && invoices.ContainsKey(a.InvoiceSubmissionId.Value)
                    ? invoices[a.InvoiceSubmissionId.Value]
                    : null;

                var booking = a.BookingId.HasValue && bookings.ContainsKey(a.BookingId.Value)
                    ? bookings[a.BookingId.Value]
                    : null;

                return new
                {
                    AssignmentId  = a.Id,
                    a.AssignedAt,
                    a.Notes,
                    a.TargetDate,
                    a.IsScheduledVisit,
                    WindowStart   = VaccineAPI.Services.VisitStatus.FormatHm(a.WindowStart),
                    a.WindowMinutes,
                    a.Area,
                    a.VisitCompletedAt,
                    a.HandoverDoneAt,
                    StopNumber    = stopNumbers.ContainsKey(a.Id) ? stopNumbers[a.Id] : (int?)null,
                    ChildId       = a.ChildId,
                    Name          = child != null ? child.Name      : "",
                    Gender        = child != null ? child.Gender    : "",
                    ChildType     = child != null ? child.Type      : "",
                    DOB           = child != null ? child.DOB       : (DateTime?)null,
                    FatherName    = child != null ? child.FatherName: "",
                    ParentMobile  = child?.User != null ? child.User.MobileNumber : "",
                    // Same normalizer NotifyParentOfAssignment already uses for the parent-facing
                    // notification, reused here so the PA can tap straight into WhatsApp with the
                    // parent instead of a 4th hand-rolled formatter. Empty string if unusable —
                    // frontend hides the chip in that case.
                    ParentWhatsApp = child?.User != null ? ToWhatsAppNumber(child.User.MobileNumber, child.User.CountryCode) : "",
                    a.IsAutoCreated,
                    a.AssignmentStatus,
                    RefusalPending = pendingRefusalAssignmentIds.Contains(a.Id),
                    MovedByPa     = movedTo.ContainsKey(a.Id) && a.TargetDate.HasValue && a.TargetDate.Value.Date == movedTo[a.Id],
                    a.IsCompleted,
                    a.IsCashConfirmedByDoctor,
                    InvoiceAmount = invoice != null ? invoice.TotalAmount : 0m,
                    HasInvoice    = invoice != null,
                    a.InvoiceSubmissionId,
                    BookingId     = a.BookingId,
                    ParentComment = booking?.Comments ?? "",
                    DoctorComment = booking?.DoctorComment ?? "",
                    // Where the PA has to go: what the parent typed on the home booking.
                    BookingAddress  = booking?.Address ?? "",
                    BookingCity     = booking?.City ?? "",
                    BookingLocation = booking?.Location ?? "",
                    Schedules     = schedules
                };
            }).ToList();

            return Ok(new { IsSuccess = true, ResponseData = result });
        }

        // DELETE /api/PAAssignment/{id}?doctorId={doctorId}&mode={UnassignOnly|FullReset}
        // Doctor-facing removal of an assignment row, with two modes:
        //   UnassignOnly (default) — removes only the PAAssignment row. The patient's
        //     vaccine/payment records and the invoice are left completely untouched.
        //   FullReset — also deletes the invoice (and any amendments) and resets the
        //     schedules this PA gave/collected payment for on this child back to
        //     "not given", crediting any consumed stock back via the inventory ledger.
        [HttpDelete("{id}")]
        public async Task<IActionResult> DeleteAssignment(long id, [FromQuery] long doctorId, [FromQuery] string mode = "UnassignOnly", [FromQuery] string? reason = null, [FromQuery] bool notifyPa = true, [FromQuery] bool allowRecordReverse = false)
        {
            // R5 (reversal.v2): removing or reversing an assignment is doctor-only. A PA token is refused here
            // whatever doctorId the caller put in the URL.
            // S0: a FullReset (it deletes the invoice and un-gives doses) is never a PA action, flag or not.
            // UnassignOnly keeps its reversal.v2 gating.
            if (AuthContext.Current?.Role == "PA"
                && (mode == "FullReset" || VaccineAPI.Services.FeatureFlags.IsOn(_db, VaccineAPI.Services.VisitReversal.FlagV2)))
                return Ok(new { IsSuccess = false, Message = VaccineAPI.Services.VisitReversal.PaCannotReverseMsg });
            var assignment = await _db.PAAssignments.FindAsync(id);
            if (assignment == null)
                return Ok(new { IsSuccess = false, Message = "Assignment not found" });
            if (assignment.DoctorId != doctorId)
                return Ok(new { IsSuccess = false, Message = "Not authorised" });

            // A record-only entry (every pinned dose given, no invoice/brand/fee/payment) is a past record moved
            // from paper. FullReset would un-give real records with no money to recover, so it needs an explicit
            // allowRecordReverse=true (the Cash table sends it only after the doctor types REVERSE). Server-side so
            // a stale screen, another page or a direct call cannot bypass the UI guard.
            if (mode == "FullReset" && !allowRecordReverse && VaccineAPI.Services.PaOwnership.IsRecordOnly(_db, id))
                return Ok(new { IsSuccess = false, Message = "This row has no money (no invoice, brand or fee). Reversing would un-give real past records. Use Approve on the Cash table, or reverse from there with confirmation." });

            using var tx = await _db.Database.BeginTransactionAsync();
            try
            {
                if (mode == "FullReset")
                {
                    var paId = assignment.PersonalAssistantId;
                    var childId = assignment.ChildId;

                    // FullReset is scoped to THIS assignment's own doses: the ones it pins (each
                    // assignment is a separate entity — one vaccine group). Resolving by the
                    // invoice link alone wiped a sibling assignment's doses whenever an invoice
                    // was shared. An assignment with no pins (legacy) falls back to the invoice
                    // stamped on it, then to the PA's not-yet-invoiced doses since it was created.
                    var visitInvoiceId = assignment.InvoiceSubmissionId;
                    var pinnedDoseIds = await _db.PAAssignmentSchedules
                        .Where(l => l.AssignmentId == assignment.Id)
                        .Select(l => l.ScheduleId)
                        .ToListAsync();

                    var schedulesQuery = _db.Schedules
                        .Include(s => s.Dose)
                        .Where(s => s.ChildId == childId);

                    List<Schedule> schedules;
                    if (pinnedDoseIds.Count > 0)
                    {
                        schedules = await schedulesQuery
                            .Where(s => pinnedDoseIds.Contains(s.Id) && (s.IsDone == true || s.InvoiceSubmissionId != null))
                            .ToListAsync();
                    }
                    else if (visitInvoiceId.HasValue)
                    {
                        schedules = await schedulesQuery
                            .Where(s => s.InvoiceSubmissionId == visitInvoiceId.Value)
                            .ToListAsync();
                    }
                    else
                    {
                        // Visit never got an invoice linked: only the PA's not-yet-invoiced doses
                        // done since this assignment was created. Anything invoiced, or done before
                        // the assignment existed, belongs to an earlier visit and is left alone.
                        var assignedAt = assignment.AssignedAt;
                        schedules = await schedulesQuery
                            .Where(s => (s.PaymentCollectorPaId == paId || s.GivenByPaId == paId)
                                        && s.InvoiceSubmissionId == null
                                        && s.DoneAt != null
                                        && s.DoneAt >= assignedAt)
                            .ToListAsync();
                    }

                    // Delete an invoice only when nothing outside this reset still references it.
                    var resetDoseIds = schedules.Select(x => x.Id).ToList();
                    var invoiceIdsToDelete = schedules
                        .Where(x => x.InvoiceSubmissionId.HasValue)
                        .Select(x => x.InvoiceSubmissionId.Value)
                        .ToList();
                    if (visitInvoiceId.HasValue) invoiceIdsToDelete.Add(visitInvoiceId.Value);
                    foreach (var invId in invoiceIdsToDelete.Distinct().ToList())
                    {
                        var stillUsed = await _db.Schedules.AnyAsync(x => x.InvoiceSubmissionId == invId && !resetDoseIds.Contains(x.Id));
                        if (stillUsed) continue;
                        _db.InvoiceAmendments.RemoveRange(_db.InvoiceAmendments.Where(am => am.InvoiceSubmissionId == invId));
                        _db.InvoiceSubmissions.RemoveRange(_db.InvoiceSubmissions.Where(i => i.Id == invId && i.ChildId == childId));
                    }

                    var inventoryEnabled = IsInventoryEnabledForDoctor(doctorId);

                    // The child's own clinic is the reliable source of truth for where a dose was
                    // actually given — assignment.ClinicId can be null or stale (e.g. the PA was
                    // reassigned, or the field was never backfilled), which silently pointed the
                    // BrandAmount lookup below at the wrong clinic and swallowed the restore.
                    var childClinicId = await _db.Childs
                        .Where(c => c.Id == childId)
                        .Select(c => c.ClinicId)
                        .FirstOrDefaultAsync();

                    var vaccineIdsToCleanUp = new HashSet<long>();

                    foreach (var s in schedules)
                    {
                        if (inventoryEnabled && s.IsDone == true && s.BrandId.HasValue)
                        {
                            var brandInventory = _db.BrandAmounts
                                .Where(b => b.BrandId == s.BrandId && b.DoctorId == doctorId && b.ClinicId == childClinicId)
                                .FirstOrDefault();

                            if (brandInventory == null)
                            {
                                // Never silently drop a stock restore — that leaves the dose
                                // reversed with nothing credited back, a permanent invisible gap.
                                await tx.RollbackAsync();
                                return Ok(new
                                {
                                    IsSuccess = false,
                                    Message = $"Inventory row not found for brand {s.BrandId} at clinic {childClinicId} — cannot safely reset schedule {s.Id}."
                                });
                            }

                            _inventory.UnadministerSync(doctorId, childClinicId, s.BrandId.Value, s.Id, s.GivenDate ?? Pkt.Today(), paId);
                        }
                        else if (!inventoryEnabled && s.IsDone == true && s.BrandId.HasValue && _inventory.HasLiveGive(s.Id))
                        {
                            // Inventory was switched off after this dose consumed stock: still reverse it.
                            _inventory.UnadministerSync(doctorId, childClinicId, s.BrandId.Value, s.Id, s.GivenDate ?? Pkt.Today(), paId);
                        }

                        // This dose was given, which (for an infinite/repeating vaccine like Flu)
                        // already inserted a brand-new future Schedule row dated GivenDate+MinGap.
                        // Reversing the give below without also removing that future row leaves it
                        // behind as a permanent orphan — same cleanup the normal UNGIVE button runs.
                        if (s.IsDone == true && InfiniteDoseCleanup.IsInfiniteDoseName(s.Dose?.Name))
                        {
                            vaccineIdsToCleanUp.Add(s.Dose.VaccineId);
                        }

                        // Same archive-before-reset as Reassign() — a FullReset wipes this PA's
                        // fingerprints from the schedule (give/skip history, payment state), and
                        // the give/ungive/skip/unskip caps need to go with it, or whichever PA
                        // picks this dose up next inherits a maxed-out counter that isn't theirs.
                        if (s.GiveCount != 0 || s.UngiveCount != 0 || s.SkipCount != 0 || s.UnskipCount != 0)
                        {
                            _db.PaActivityLogs.Add(new PaActivityLog
                            {
                                PaId = paId,
                                DoctorId = doctorId,
                                ClinicId = assignment.ClinicId,
                                PatientId = childId,
                                ActionCode = "ReassignCounterSnapshot",
                                Description = $"PA counters archived on FullReset of schedule {s.Id}",
                                Notes = $"Give={s.GiveCount}, Ungive={s.UngiveCount}, Skip={s.SkipCount}, Unskip={s.UnskipCount}",
                                ArchivedGiveCount = s.GiveCount,
                                ArchivedUngiveCount = s.UngiveCount,
                                ArchivedSkipCount = s.SkipCount,
                                ArchivedUnskipCount = s.UnskipCount,
                                ActionDate = DateTime.UtcNow
                            });

                            s.GiveCount = 0;
                            s.UngiveCount = 0;
                            s.SkipCount = 0;
                            s.UnskipCount = 0;
                        }

                        s.IsDone = false;
                        s.GivenDate = null;
                        s.DoneAt = null;
                        s.InvoiceSubmissionId = null;
                        s.GivenByPaId = null;
                        s.PaymentMode = "Cash";
                        s.OnlineService = null;
                        s.IsPaymentApproved = false;
                        s.BrandId = null;
                        s.Amount = null;
                        s.PaymentCollectorPaId = null;
                        s.IsPaymentCollected = false;
                        s.IsSkip = false;
                        s.SkippedByPaId = null;
                        s.SkippedAt = null;
                    }

                    // The cleanup queries the DB for undone rows: the doses reset above are still
                    // IsDone=true there until saved, so without this flush it never sees the reset
                    // row and leaves the dose's spawned next-year row behind (still inside the tx).
                    if (vaccineIdsToCleanUp.Count > 0)
                        await _db.SaveChangesAsync();

                    foreach (var vaccineId in vaccineIdsToCleanUp)
                    {
                        InfiniteDoseCleanup.RemoveExtraUndoneRows(_db, childId, vaccineId);
                    }
                }

                // A FullReset resolves any pending "patient refused at home" request for this
                // assignment, in the same transaction — so Approved always means really reversed.
                if (mode == "FullReset")
                {
                    var pendingRefusals = await _db.VaccineRefusals
                        .Where(r => r.AssignmentId == assignment.Id && r.Status == "Pending")
                        .ToListAsync();
                    foreach (var r in pendingRefusals)
                    {
                        r.Status = "Approved";
                        r.ResolvedAt = DateTime.UtcNow;
                        // Logged here, while the assignment still exists: ApproveRefusal re-read the
                        // assignment after this method had deleted it, so the entry was never written.
                        VaccineAPI.Services.AssignmentAudit.Add(_db, "RefusalApproved", assignment, "DOCTOR", doctorId,
                            "Approved the PA's refusal-at-home report", r.Reason);
                    }
                }

                // The assignment's pin rows go with it (they used to be left dangling).
                _db.PAAssignmentSchedules.RemoveRange(_db.PAAssignmentSchedules.Where(l => l.AssignmentId == assignment.Id));
                // The assignment row is deleted, so this log row is the only lasting record of who
                // removed it, when, and in which mode. It commits in the same transaction.
                VaccineAPI.Services.AssignmentAudit.Add(_db, mode == "FullReset" ? "Reversed" : "Removed", assignment, "DOCTOR", doctorId,
                    mode == "FullReset" ? "Visit reversed: doses ungiven, stock returned, invoice deleted" : "Assignment removed (doses and invoice untouched)",
                    reason, new { mode, paId = assignment.PersonalAssistantId });
                _db.PAAssignments.Remove(assignment);

                if (notifyPa && !assignment.IsCompleted)
                {
                    var removedKid = await _db.Childs.FindAsync(assignment.ChildId);
                    VaccineAPI.Services.NotifyHelper.Add(_db, "PaAssignmentRemoved", "PA", assignment.PersonalAssistantId, "Assignment removed",
                        $"{removedKid?.Name ?? "A patient"} was removed from your assignments by the doctor.", assignment.ChildId, assignment.ClinicId);
                }

                await _db.SaveChangesAsync();
                await tx.CommitAsync();
                return Ok(new { IsSuccess = true });
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync();
                return Ok(new { IsSuccess = false, Message = ex.Message });
            }
        }

        private bool IsInventoryEnabledForDoctor(long doctorId)
        {
            var doctorAllowInventory = _db.Doctors
                .Where(d => d.Id == doctorId)
                .Select(d => (bool?)d.AllowInventory)
                .FirstOrDefault();

            return doctorAllowInventory ?? false;
        }

        // POST /api/PAAssignment/{id}/complete
        [HttpPost("{id}/complete")]
        public async Task<IActionResult> Complete(long id, [FromQuery] long? paId = null)
        {
            var assignment = await _db.PAAssignments.FindAsync(id);
            if (assignment == null)
                return Ok(new { IsSuccess = false, Message = "Assignment not found" });

            if (assignment.IsCancelled)
                return Ok(new { IsSuccess = false, Message = "Assignment is already cancelled" });

            // Ownership check: PA can only complete their own assignment
            if (paId.HasValue && assignment.PersonalAssistantId != paId.Value)
                return Ok(new { IsSuccess = false, Message = "You are not authorised to complete this assignment" });

            // Payment gate: all schedules pinned to this assignment with a non-zero amount
            // must have payment recorded — exact via PAAssignmentSchedule, no date window.
            var unpaid = _db.PAAssignmentSchedules
                .Where(l => l.AssignmentId == assignment.Id)
                .Join(_db.Schedules, l => l.ScheduleId, s => s.Id, (l, s) => s)
                .Where(s => !s.IsPaymentCollected && s.Amount > 0)
                .Join(_db.Doses, s => s.DoseId, d => d.Id, (s, d) => d.Name)
                .ToList();

            if (unpaid.Any())
                return Ok(new { IsSuccess = false, Message = "Please record payment mode before completing. Unpaid vaccines: " + string.Join(", ", unpaid) });

            assignment.IsCompleted  = true;
            assignment.CompletedAt  = DateTime.UtcNow;
            VaccineAPI.Services.AssignmentAudit.Add(_db, "Completed", assignment, paId.HasValue ? "PA" : "DOCTOR", paId ?? assignment.DoctorId,
                "Marked complete");

            try { await _db.SaveChangesAsync(); }
            catch (Exception ex)
            {
                return Ok(new { IsSuccess = false, Message = ex.InnerException?.Message ?? ex.Message });
            }

            return Ok(new { IsSuccess = true });
        }

        // PATCH /api/PAAssignment/{id}/approve-record
        // Doctor attests a no-money PA entry (HISTORICAL_ENTRY_PA_OWNERSHIP_SPEC.md, Approve design).
        // Everything is decided from the DB here; a stale screen cannot approve a row that gained
        // an invoice, fee, brand or payment after it loaded. Does NOT cancel the assignment and
        // never touches the cash-confirm columns.
        [HttpPatch("{id}/approve-record")]
        public async Task<IActionResult> ApproveRecord(long id, [FromBody] ApproveRecordDto dto)
        {
            var asg = await _db.PAAssignments.FindAsync(id);
            if (asg == null)
                return Ok(new { IsSuccess = false, Message = "Assignment not found" });

            var doctor = await _db.Doctors.FirstOrDefaultAsync(d => d.Id == asg.DoctorId);
            if (doctor == null || !await VerifyCaller(dto.CallerUserId, dto.SecurityStamp) || dto.CallerUserId!.Value != doctor.UserId)
                return Ok(new { IsSuccess = false, Message = "Not authorised to approve this record." });

            if (asg.IsCancelled)
                return Ok(new { IsSuccess = false, Message = "This assignment is cancelled." });
            if (asg.IsCashConfirmedByDoctor)
                return Ok(new { IsSuccess = false, Message = "Cash is already confirmed on this assignment." });
            if (asg.RecordApprovedAt.HasValue)
                return Ok(new { IsSuccess = false, Message = "Already approved." });

            if (!VaccineAPI.Services.PaOwnership.IsRecordOnly(_db, asg.Id))
                return Ok(new { IsSuccess = false, Message = "This row now has money, a brand or an invoice, so it cannot be approved as a record. Refresh the page and use Confirm." });

            asg.RecordApprovedAt = DateTime.UtcNow;
            asg.RecordApprovedBy = doctor.Id;
            VaccineAPI.Services.AssignmentAudit.Add(_db, "RecordApproved", asg, "DOCTOR", doctor.Id,
                "Record-only entry approved by doctor (no invoice, no brand, no fee)");

            try { await _db.SaveChangesAsync(); }
            catch (Exception ex)
            {
                return Ok(new { IsSuccess = false, Message = ex.InnerException?.Message ?? ex.Message });
            }
            return Ok(new { IsSuccess = true, ApprovedAt = asg.RecordApprovedAt });
        }

        // PATCH /api/PAAssignment/{id}/cancel
        [HttpPatch("{id}/cancel")]
        public async Task<IActionResult> Cancel(long id, [FromBody] CancelAssignmentDto dto)
        {
            var assignment = await _db.PAAssignments.FindAsync(id);
            if (assignment == null)
                return Ok(new { IsSuccess = false, Message = "Assignment not found" });

            if (assignment.IsCompleted)
                return Ok(new { IsSuccess = false, Message = "Assignment is already completed" });

            if (assignment.IsCancelled)
                return Ok(new { IsSuccess = false, Message = "Assignment is already cancelled" });

            // PA can only cancel their own; doctor can cancel any under their DoctorId
            if (dto.CallerType == "PA" && assignment.PersonalAssistantId != dto.CallerId)
                return Ok(new { IsSuccess = false, Message = "You are not authorised to cancel this assignment" });

            if (dto.CallerType == "DOCTOR" && assignment.DoctorId != dto.CallerId)
                return Ok(new { IsSuccess = false, Message = "You are not authorised to cancel this assignment" });

            // PA_CANCEL_REDESIGN_SPEC.md §3.1: a PA cancel must prove it is this assignment's PA (login stamp,
            // not ids in the body, and not the token, which does not survive an API restart on prod).
            if (dto.CallerType == "PA" && !await IsAssignmentPaCaller(assignment, dto.CallerUserId, dto.SecurityStamp))
                return Ok(new { IsSuccess = false, Message = "You are not authorised to cancel this assignment" });

            // Cancel only calls off the PA's task. Once a dose is given or payment is recorded it would
            // leave given doses and collected cash with no owner, so neither PA nor doctor may use it:
            // the PA must ask the doctor, the doctor must Reassign / Take back / Reverse instead
            // (PA_TRACKING_MERGE_SPEC.md section 2).
            var hasGivenOrPaid = await _db.PAAssignmentSchedules
                .Where(l => l.AssignmentId == assignment.Id)
                .Join(_db.Schedules, l => l.ScheduleId, s => s.Id, (l, s) => s)
                .AnyAsync(s => s.IsDone == true || s.IsPaymentCollected == true);

            if (hasGivenOrPaid && dto.CallerType == "PA")
                return BadRequest(new { IsSuccess = false, Message = "This assignment has vaccines given or payment recorded and can no longer be self-cancelled. Please contact the doctor." });

            if (hasGivenOrPaid && dto.CallerType == "DOCTOR")
                return Ok(new { IsSuccess = false, Message = "Vaccines are already given or payment is recorded, so this assignment cannot be cancelled. Reassign it to another PA, or reverse the visit." });

            // A PA must say why (spec D2). "Family wants another day" is not a cancel: it is pa-move.
            if (dto.CallerType == "PA")
            {
                var label = CancelReasonLabel(dto.ReasonCode);
                var note = (dto.Reason ?? "").Trim();
                if (label == null)
                    return Ok(new { IsSuccess = false, Message = "Pick a reason for cancelling." });
                if (dto.ReasonCode == "OTHER" && note.Length == 0)
                    return Ok(new { IsSuccess = false, Message = "Write the reason for cancelling." });
                dto.Reason = note.Length > 0 ? label + ": " + note : label;
            }

            assignment.IsCancelled  = true;
            assignment.CancelledAt  = DateTime.UtcNow;
            assignment.CancelReason = dto.Reason;
            assignment.CancelledBy  = dto.CallerType == "PA" ? "PA" : "DOCTOR";
            VaccineAPI.Services.AssignmentAudit.Add(_db, "Cancelled", assignment, dto.CallerType == "PA" ? "PA" : "DOCTOR", dto.CallerId,
                "Assignment cancelled (task only)", dto.Reason);

            // The refusal report closes, the linked home booking waits for the doctor again, and the PA and the
            // parent are told (PA_ASSIGN_FIXES_SPEC.md R1, R4).
            var cancelledByPa = dto.CallerType == "PA";
            await VaccineAPI.Services.VisitFollowThrough.CloseRefusals(_db, assignment, VaccineAPI.Services.VisitFollowThrough.RefusalClosed,
                cancelledByPa ? "PA" : "DOCTOR", dto.CallerId, "Refusal report closed: the assignment was cancelled");
            var bookingReopened = await VaccineAPI.Services.VisitFollowThrough.ReopenBooking(_db, assignment, Pkt.Today());
            await VaccineAPI.Services.VisitFollowThrough.TellAssignmentCancelled(_db, assignment, cancelledByPa, bookingReopened, Pkt.Today());

            try { await _db.SaveChangesAsync(); }
            catch (Exception ex)
            {
                return Ok(new { IsSuccess = false, Message = ex.InnerException?.Message ?? ex.Message });
            }

            // Notify doctor by email (fire-and-forget)
            if (dto.CallerType == "PA")
            {
                var cKid = await _db.Childs.FindAsync(assignment.ChildId);
                var cPa = await _db.PersonalAssistant.FindAsync(assignment.PersonalAssistantId);
                VaccineAPI.Services.NotifyHelper.Add(_db, "PaCancelled", "DOCTOR", assignment.DoctorId, "Visit cancelled by PA",
                    $"{cPa?.Name ?? "Your PA"} cancelled {cKid?.Name ?? "a patient"}'s visit: {assignment.CancelReason}. Tap to assign again.", assignment.ChildId, assignment.ClinicId);
                await _db.SaveChangesAsync();
                var doctor = await _db.Doctors.FindAsync(assignment.DoctorId);
                if (doctor != null && !string.IsNullOrEmpty(doctor.Email))
                {
                    var paUser = await _db.PersonalAssistant.FindAsync(assignment.PersonalAssistantId);
                    var paNameStr    = paUser?.Name ?? "Your PA";
                    var child        = await _db.Childs.FindAsync(assignment.ChildId);
                    var childNameStr = child?.Name ?? "a patient";
                    var reasonStr    = dto.Reason ?? "No reason given";
                    var cancelSender = EmailSenderResolver.Resolve(doctor, _db);
                    _ = Task.Run(() => UserEmail.SendEmail(
                        doctor.Email,
                        $"{paNameStr} cancelled the visit for patient {childNameStr}: {reasonStr}. Open PA Assignment Tracking to assign it again.",
                        "PA Assignment Cancelled",
                        sender: cancelSender
                    ));
                }
            }

            return Ok(new { IsSuccess = true, BookingReopened = bookingReopened });
        }

        // PATCH /api/PAAssignment/{id}/pa-move
        // The PA moves their own visit because the family asked for another day (PA_CANCEL_REDESIGN_SPEC.md
        // §3.2, decision D1: no doctor approval, the doctor is told). Only the visit date moves; the doses'
        // own due dates stay. Same open/nothing-given rule as a PA cancel.
        [HttpPatch("{id}/pa-move")]
        public async Task<IActionResult> PaMove(long id, [FromBody] PaMoveDto dto)
        {
            var a = await _db.PAAssignments.FindAsync(id);
            if (a == null)
                return Ok(new { IsSuccess = false, Message = "Assignment not found" });
            if (!await IsAssignmentPaCaller(a, dto.CallerUserId, dto.SecurityStamp))
                return Ok(new { IsSuccess = false, Message = "You are not authorised to move this visit" });
            if (a.IsCancelled || a.IsCompleted || a.IsCashConfirmedByDoctor || a.AssignmentStatus == "PendingHandover")
                return Ok(new { IsSuccess = false, Message = "This visit is already closed." });

            var hasGivenOrPaid = await _db.PAAssignmentSchedules
                .Where(l => l.AssignmentId == a.Id)
                .Join(_db.Schedules, l => l.ScheduleId, s => s.Id, (l, s) => s)
                .AnyAsync(s => s.IsDone == true || s.IsPaymentCollected == true);
            if (hasGivenOrPaid)
                return Ok(new { IsSuccess = false, Message = "Vaccines are already given or payment is recorded, so this visit cannot be moved. Please contact the doctor." });

            var newDate = dto.NewDate.Date;
            if (newDate < Pkt.Today().Date)
                return Ok(new { IsSuccess = false, Message = "Pick today or a later date." });
            if (a.TargetDate.HasValue && a.TargetDate.Value.Date == newDate)
                return Ok(new { IsSuccess = false, Message = "The visit is already on that date." });

            var oldDate = a.TargetDate;
            a.TargetDate = newDate;
            // Same as a doctor date move on a scheduled home visit: the time no longer applies on the new
            // day (time TBD, area kept), so the stop order recomputes.
            var timeCleared = a.IsScheduledVisit && a.WindowStart.HasValue;
            if (timeCleared) a.WindowStart = null;
            await VaccineAPI.Services.VisitFollowThrough.CloseRefusals(_db, a, VaccineAPI.Services.VisitFollowThrough.RefusalMoved,
                "PA", a.PersonalAssistantId, "Refusal report closed: the visit moved to another day");

            VaccineAPI.Services.AssignmentAudit.Add(_db, "VisitMovedByPa", a, "PA", a.PersonalAssistantId,
                "Visit moved " + (oldDate.HasValue ? "from " + oldDate.Value.ToString("dd MMM yyyy") + " " : "")
                + "to " + newDate.ToString("dd MMM yyyy") + ": family asked" + (timeCleared ? "; visit time cleared" : ""),
                "Family wants another day", new { from = oldDate, to = newDate, timeCleared });

            var kid = await _db.Childs.FindAsync(a.ChildId);
            var pa = await _db.PersonalAssistant.FindAsync(a.PersonalAssistantId);
            var name = kid?.Name ?? "a patient";
            VaccineAPI.Services.NotifyHelper.Add(_db, "PaMoved", "DOCTOR", a.DoctorId, "Visit moved by PA",
                $"{pa?.Name ?? "Your PA"} moved {name} to {newDate:dd MMM}: family asked.", a.ChildId, a.ClinicId);
            if (a.IsScheduledVisit && kid != null)
                VaccineAPI.Services.NotifyHelper.Add(_db, "VisitChanged", "PARENT", kid.UserId, "Home visit updated",
                    $"{kid.Name}'s home visit has moved to {newDate:dd MMM}. The visit time will be confirmed.", a.ChildId, a.ClinicId);

            try { await _db.SaveChangesAsync(); }
            catch (Exception ex)
            {
                return Ok(new { IsSuccess = false, Message = ex.InnerException?.Message ?? ex.Message });
            }
            return Ok(new { IsSuccess = true });
        }

        // PATCH /api/PAAssignment/{id}/follow-up-closed
        // Doctor taps "No visit needed" on a visit a PA cancelled, so it leaves the Needs-you panel
        // (PA_CANCEL_REDESIGN_SPEC.md §3.4, decision D4: no reason asked). Idempotent.
        [HttpPatch("{id}/follow-up-closed")]
        public async Task<IActionResult> FollowUpClosed(long id, [FromBody] VisitActionDto dto)
        {
            var a = await _db.PAAssignments.FindAsync(id);
            if (a == null || a.DoctorId != dto.DoctorId)
                return Ok(new { IsSuccess = false, Message = "Assignment not found" });
            if (!(await VerifyDoctorCaller(dto.DoctorId, dto.CallerUserId, dto.SecurityStamp)).Ok)
                return Ok(new { IsSuccess = false, Message = "Not authorised." });
            if (!a.IsCancelled || a.CancelledBy != "PA")
                return Ok(new { IsSuccess = false, Message = "Only a visit cancelled by a PA can be closed here." });

            if (!a.FollowUpClosedAt.HasValue)
            {
                a.FollowUpClosedAt = DateTime.UtcNow;
                VaccineAPI.Services.AssignmentAudit.Add(_db, "FollowUpClosed", a, "DOCTOR", a.DoctorId,
                    "No visit needed after the PA cancelled");
                try { await _db.SaveChangesAsync(); }
                catch (Exception ex)
                {
                    return Ok(new { IsSuccess = false, Message = ex.InnerException?.Message ?? ex.Message });
                }
            }
            return Ok(new { IsSuccess = true });
        }

        // POST /api/PAAssignment/{id}/request-refusal
        // PA-only: the patient refused at home. Allowed from assignment until the payment mode
        // is recorded. Nothing is reversed here — the doctor's approval does that.
        [HttpPost("{id}/request-refusal")]
        public async Task<IActionResult> RequestRefusal(long id, [FromBody] CancelAssignmentDto dto)
        {
            var assignment = await _db.PAAssignments.FindAsync(id);
            if (assignment == null)
                return Ok(new { IsSuccess = false, Message = "Assignment not found" });
            if (assignment.IsCompleted || assignment.IsCancelled)
                return Ok(new { IsSuccess = false, Message = "This assignment is already closed" });
            if (assignment.PersonalAssistantId != dto.CallerId)
                return Ok(new { IsSuccess = false, Message = "You are not authorised for this assignment" });

            if (await _db.VaccineRefusals.AnyAsync(r => r.AssignmentId == id && r.Status == "Pending"))
                return Ok(new { IsSuccess = false, Message = "A refusal request is already awaiting the doctor" });

            // Payment mode already recorded no longer blocks the REQUEST (spec §11 R2): the PA still cannot
            // cancel alone, the doctor decides and approval reverses everything. Once the doctor has
            // confirmed the cash it is counted, so changes go through an Amendment instead.
            if (assignment.IsCashConfirmedByDoctor)
                return Ok(new { IsSuccess = false, Message = "Cash is already confirmed for this assignment. Changes go through an Amendment." });

            _db.VaccineRefusals.Add(new VaccineRefusal
            {
                AssignmentId = assignment.Id,
                ChildId = assignment.ChildId,
                DoctorId = assignment.DoctorId,
                PaId = assignment.PersonalAssistantId,
                Reason = dto.Reason,
                Status = "Pending",
                RequestedAt = DateTime.UtcNow
            });

            // In-app bell notification for the doctor (shown in the top-bar bell + Notifications page)
            var notifPa = await _db.PersonalAssistant.FindAsync(assignment.PersonalAssistantId);
            var notifChild = await _db.Childs.FindAsync(assignment.ChildId);
            var priorRefusals = await _db.VaccineRefusals
                .CountAsync(r => r.ChildId == assignment.ChildId && r.Status == "Approved");
            _db.Notifications.Add(new Notification
            {
                Type          = "PaRefusal",
                RecipientType = "DOCTOR",
                RecipientId   = assignment.DoctorId,
                ChildId       = assignment.ChildId,
                ClinicId      = assignment.ClinicId,
                Title         = $"Refused at home: {notifChild?.Name ?? "a patient"}",
                Message       = $"{notifPa?.Name ?? "Your PA"} reports the family refused. Tap to reverse or reassign the visit."
                                + (priorRefusals > 0 ? $" Refused before: {priorRefusals} time{(priorRefusals > 1 ? "s" : "")}." : "")
                                + (string.IsNullOrWhiteSpace(dto.Reason) ? "" : $" Reason: {dto.Reason}"),
                IsRead        = false,
                CreatedAt     = DateTime.UtcNow
            });
            VaccineAPI.Services.AssignmentAudit.Add(_db, "RefusalRequested", assignment, "PA", dto.CallerId,
                "PA reported the client refused at home", dto.Reason);

            try { await _db.SaveChangesAsync(); }
            catch (Exception ex)
            {
                return Ok(new { IsSuccess = false, Message = ex.InnerException?.Message ?? ex.Message });
            }

            var doctor = await _db.Doctors.FindAsync(assignment.DoctorId);
            if (doctor != null && !string.IsNullOrEmpty(doctor.Email))
            {
                var paUser = notifPa;
                var paNameStr = paUser?.Name ?? "Your PA";
                var child = notifChild;
                var childNameStr = child?.Name ?? "a patient";
                var reasonStr = dto.Reason ?? "No reason given";
                var refusalSender = EmailSenderResolver.Resolve(doctor, _db);
                _ = Task.Run(() => UserEmail.SendEmail(
                    doctor.Email,
                    $"The family of {childNameStr} refused the vaccination at home (reported by {paNameStr}). Reason: {reasonStr}. Open the VacDoc app to reverse the visit, or to reassign it to another PA or another date.",
                    "Patient Refused at Home — Approval Needed",
                    sender: refusalSender
                ));
            }

            return Ok(new { IsSuccess = true });
        }

        // GET /api/PAAssignment/pending-refusals/{doctorId}
        [HttpGet("pending-refusals/{doctorId}")]
        public async Task<IActionResult> GetPendingRefusals(long doctorId)
        {
            var pending = await _db.VaccineRefusals
                .Where(r => r.DoctorId == doctorId && r.Status == "Pending")
                .OrderByDescending(r => r.RequestedAt)
                .ToListAsync();
            // A report left Pending on an assignment that was since reassigned, cancelled or removed asks nothing of
            // the doctor: its vaccines may already belong to another PA (PA_ASSIGN_FIXES_SPEC.md R1).
            var pendingAsgIds = pending.Select(r => r.AssignmentId).Distinct().ToList();
            var openAsgs = await _db.PAAssignments.Where(a => pendingAsgIds.Contains(a.Id) && !a.IsCancelled).ToDictionaryAsync(a => a.Id);
            pending = pending.Where(r => openAsgs.ContainsKey(r.AssignmentId)).ToList();
            var startedAsgIds = await _db.PAAssignmentSchedules.Where(l => pendingAsgIds.Contains(l.AssignmentId))
                .Join(_db.Schedules, l => l.ScheduleId, s => s.Id, (l, s) => new { l.AssignmentId, s.IsDone })
                .Where(x => x.IsDone).Select(x => x.AssignmentId).Distinct().ToListAsync();

            var childIds = pending.Select(r => r.ChildId).Distinct().ToList();
            var childNames = await _db.Childs
                .Where(c => childIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, c => c.Name ?? "");
            var paIds = pending.Select(r => r.PaId).Distinct().ToList();
            var paNames = await _db.PersonalAssistant
                .Where(p => paIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, p => p.Name ?? "");
            var priorCounts = await _db.VaccineRefusals
                .Where(r => childIds.Contains(r.ChildId) && r.Status == "Approved")
                .GroupBy(r => r.ChildId)
                .Select(g => new { ChildId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.ChildId, x => x.Count);

            var result = pending.Select(r => new
            {
                RefusalId = r.Id,
                AssignmentId = r.AssignmentId,
                ChildId = r.ChildId,
                ChildName = childNames.ContainsKey(r.ChildId) ? childNames[r.ChildId] : "",
                PaId = r.PaId,
                PaName = paNames.ContainsKey(r.PaId) ? paNames[r.PaId] : "",
                RequestedAt = r.RequestedAt,
                Reason = r.Reason,
                PriorRefusals = priorCounts.ContainsKey(r.ChildId) ? priorCounts[r.ChildId] : 0,
                // The visit as it stands, so the doctor's Reassign sheet opens on it.
                openAsgs[r.AssignmentId].TargetDate,
                openAsgs[r.AssignmentId].IsScheduledVisit,
                WindowStart = VaccineAPI.Services.VisitStatus.FormatHm(openAsgs[r.AssignmentId].WindowStart),
                openAsgs[r.AssignmentId].WindowMinutes,
                openAsgs[r.AssignmentId].Area,
                openAsgs[r.AssignmentId].Notes,
                openAsgs[r.AssignmentId].BookingId,
                openAsgs[r.AssignmentId].ClinicId,
                HasGiven = startedAsgIds.Contains(r.AssignmentId)
            });

            return Ok(new { IsSuccess = true, ResponseData = result });
        }

        // PATCH /api/PAAssignment/{id}/approve-refusal?doctorId=
        // Approving IS the reversal: runs the existing FullReset (ungive, stock back, invoice
        // deleted, payment cleared, assignment removed), which marks the request Approved in
        // its own transaction. If the reset fails the request stays Pending.
        [HttpPatch("{id}/approve-refusal")]
        public async Task<IActionResult> ApproveRefusal(long id, [FromQuery] long doctorId)
        {
            var request = await _db.VaccineRefusals
                .FirstOrDefaultAsync(r => r.AssignmentId == id && r.Status == "Pending");
            if (request == null)
                return Ok(new { IsSuccess = false, Message = "This request has already been resolved" });
            if (request.DoctorId != doctorId)
                return Ok(new { IsSuccess = false, Message = "Not authorised" });
            var approveAsg = await _db.PAAssignments.FindAsync(id);
            // Never reverse on a report whose assignment moved on: a reassigned visit keeps the old row's invoice
            // link, so this would un-give the new PA's vaccines (PA_ASSIGN_FIXES_SPEC.md R1).
            if (approveAsg == null || approveAsg.IsCancelled)
            {
                request.Status = VaccineAPI.Services.VisitFollowThrough.RefusalClosed;
                request.ResolvedAt = DateTime.UtcNow;
                await _db.SaveChangesAsync();
                return Ok(new { IsSuccess = false, Message = "This visit was already reassigned or closed, so there is nothing to reverse." });
            }
            if (approveAsg.IsCashConfirmedByDoctor)
                return Ok(new { IsSuccess = false, Message = "Cash is already confirmed for this assignment. Changes go through an Amendment." });

            var approveResult = await DeleteAssignment(id, doctorId, "FullReset",
                "Client refused at home" + (string.IsNullOrWhiteSpace(request.Reason) ? "" : ": " + request.Reason),
                notifyPa: false, // the PA gets "Refusal approved" below instead
                allowRecordReverse: true); // a doctor-approved refusal is itself the reversal decision
            if (await _db.VaccineRefusals.AnyAsync(r => r.Id == request.Id && r.Status == "Approved"))
            {
                // The RefusalApproved audit row is written inside DeleteAssignment's transaction.
                var apRefKid = await _db.Childs.FindAsync(request.ChildId);
                VaccineAPI.Services.NotifyHelper.Add(_db, "PaRefusalApproved", "PA", request.PaId, "Refusal approved",
                    $"Your \"refused at home\" report for {apRefKid?.Name ?? "the patient"} was approved.", request.ChildId, null);
                await _db.SaveChangesAsync();
            }
            return approveResult;
        }

        // PATCH /api/PAAssignment/{id}/reject-refusal
        [HttpPatch("{id}/reject-refusal")]
        public async Task<IActionResult> RejectRefusal(long id, [FromBody] RejectCancelDto dto)
        {
            var request = await _db.VaccineRefusals
                .FirstOrDefaultAsync(r => r.AssignmentId == id && r.Status == "Pending");
            if (request == null)
                return Ok(new { IsSuccess = false, Message = "This request has already been resolved" });
            if (request.DoctorId != dto.DoctorId)
                return Ok(new { IsSuccess = false, Message = "Not authorised" });

            var rjAsg = await _db.PAAssignments.FindAsync(request.AssignmentId);
            // An older screen may still list a report whose visit has moved on. "The assignment stays active" would be untrue.
            if (rjAsg == null || rjAsg.IsCancelled)
            {
                request.Status = VaccineAPI.Services.VisitFollowThrough.RefusalClosed;
                request.ResolvedAt = DateTime.UtcNow;
                await _db.SaveChangesAsync();
                return Ok(new { IsSuccess = false, Message = "This visit was already reassigned or closed, so there is nothing to reject." });
            }

            request.Status = "Rejected";
            request.ResolvedAt = DateTime.UtcNow;
            request.RejectionNote = dto.Notes;
            VaccineAPI.Services.AssignmentAudit.Add(_db, "RefusalRejected", rjAsg, "DOCTOR", dto.DoctorId,
                    "Doctor rejected the refusal report; the visit continues", dto.Notes);

            try { await _db.SaveChangesAsync(); }
            catch (Exception ex)
            {
                return Ok(new { IsSuccess = false, Message = ex.InnerException?.Message ?? ex.Message });
            }

            var rjRefKid = await _db.Childs.FindAsync(request.ChildId);
            VaccineAPI.Services.NotifyHelper.Add(_db, "PaRefusalRejected", "PA", request.PaId, "Refusal rejected",
                $"Your \"refused at home\" report for {rjRefKid?.Name ?? "the patient"} was rejected. The assignment stays active.", request.ChildId, null);
            await _db.SaveChangesAsync();

            var pa = await _db.PersonalAssistant.FindAsync(request.PaId);
            if (pa != null && !string.IsNullOrEmpty(pa.Email))
            {
                var child = await _db.Childs.FindAsync(request.ChildId);
                var childNameStr = child?.Name ?? "the patient";
                var reason = !string.IsNullOrEmpty(dto.Notes) ? dto.Notes : "No reason given";
                var rejectDoctor = await _db.Doctors.FindAsync(request.DoctorId);
                var rejectSender = EmailSenderResolver.Resolve(rejectDoctor, _db);
                _ = Task.Run(() => UserEmail.SendEmail(
                    pa.Email,
                    $"Hi {pa.Name},<br><br>Your \"refused at home\" request for patient <b>{childNameStr}</b> was <b>rejected</b>.<br>Note: {reason}<br><br>The assignment remains active.",
                    "Refusal Request Rejected",
                    sender: rejectSender
                ));
            }

            return Ok(new { IsSuccess = true, Message = "Request rejected" });
        }

        // GET /api/PAAssignment/refusal-flag/{childId}
        // Golden marker data. Active while the child has an approved refusal and no dose has
        // been given since it was approved. Count is the child's total approved refusals.
        [HttpGet("refusal-flag/{childId}")]
        public async Task<IActionResult> GetRefusalFlag(long childId)
        {
            var approved = await _db.VaccineRefusals
                .Where(r => r.ChildId == childId && r.Status == "Approved")
                .OrderByDescending(r => r.ResolvedAt)
                .ToListAsync();

            if (!approved.Any())
                return Ok(new { IsSuccess = true, ResponseData = new { Active = false, Count = 0 } });

            var last = approved.First();
            var givenSince = await _db.Schedules
                .AnyAsync(s => s.ChildId == childId && s.IsDone == true && s.DoneAt != null && s.DoneAt > last.ResolvedAt);

            return Ok(new
            {
                IsSuccess = true,
                ResponseData = new { Active = !givenSince, Count = approved.Count, LastAt = last.ResolvedAt, LastReason = last.Reason }
            });
        }

        // PATCH /api/PAAssignment/{id}/reassign
        // dto.RequestingManagerId: set when a Manager (not the doctor) is initiating the
        // reassign from the shared PA Assignment Tracking view. Requires ReassignPaTask, and
        // the assignment's own clinic must be one the Manager has ManagerAccess to — same fence
        // as GetForDoctor's requestingManagerId, so a Manager can't reassign an assignment they
        // weren't even allowed to see.
        [HttpPatch("{id}/reassign")]
        public async Task<IActionResult> Reassign(long id, [FromBody] ReassignDto dto)
        {
            var old = await _db.PAAssignments.FindAsync(id);
            if (old == null)
                return Ok(new { IsSuccess = false, Message = "Assignment not found" });

            if (dto.RequestingManagerId.HasValue)
            {
                var managerPerm = await _db.ManagerPermissions.FirstOrDefaultAsync(p => p.ManagerId == dto.RequestingManagerId.Value);
                if (managerPerm == null || !managerPerm.ReassignPaTask)
                    return Ok(new { IsSuccess = false, Message = "You do not have permission to reassign PA tasks." });

                if (old.ClinicId.HasValue)
                {
                    var hasAccess = await _db.ManagerAccess.AnyAsync(a =>
                        a.ManagerId == dto.RequestingManagerId.Value && a.ClinicId == old.ClinicId.Value);
                    if (!hasAccess)
                        return Ok(new { IsSuccess = false, Message = "This assignment's clinic is outside your access." });
                }
            }
            else
            {
                // Doctor-initiated reassign (e.g. vaccine.page.ts's reassign popup) — caller
                // must be the owning doctor, verified the same way the manager path is fenced
                // above rather than trusting old.DoctorId's own request implicitly.
                var doctor = await _db.Doctors.FirstOrDefaultAsync(d => d.Id == old.DoctorId);
                if (doctor == null || !await VerifyCaller(dto.CallerUserId, dto.SecurityStamp) || dto.CallerUserId!.Value != doctor.UserId)
                    return Ok(new { IsSuccess = false, Message = "Not authorised to reassign this assignment." });
            }

            if (old.IsCompleted)
                return Ok(new { IsSuccess = false, Message = "Cannot reassign a completed assignment" });

            if (old.IsCancelled)
                return Ok(new { IsSuccess = false, Message = "Cannot reassign a cancelled assignment" });

            // The home booking this visit is for, when the caller names one the assignment does not carry yet.
            // A cancelled or dismissed booking lets go of its visit; an open one does not, and the doctor is told
            // instead of the new booking silently staying unconfirmed.
            Booking? linkBooking = null;
            if (dto.BookingId.HasValue && dto.BookingId != old.BookingId)
            {
                if (old.BookingId.HasValue && await _db.Bookings.AnyAsync(b => b.Id == old.BookingId.Value && (b.Status == "Pending" || b.Status == "Confirmed")))
                    return Ok(new { IsSuccess = false, Message = "This visit is already for another home booking of this patient. To move only the visit, use Reassign on the patient's page." });
                linkBooking = await _db.Bookings.FirstOrDefaultAsync(b => b.Id == dto.BookingId.Value && b.ChildId == old.ChildId);
                if (linkBooking == null)
                    return Ok(new { IsSuccess = false, Message = "Booking not found for this patient." });
                if (linkBooking.Status != "Pending" && linkBooking.Status != "Confirmed")
                    return Ok(new { IsSuccess = false, Message = "This booking is already closed." });
                if (await _db.PAAssignments.AnyAsync(x => x.BookingId == linkBooking.Id && !x.IsCancelled))
                    return Ok(new { IsSuccess = false, Message = "This booking already has a PA assignment." });
            }
            var homeBookingId = linkBooking?.Id ?? old.BookingId;

            // Visit fields. A caller that sends IsScheduledVisit (the vaccine page Reassign sheet)
            // sets them, checked exactly like EditVisit. A caller that does not (tracking page)
            // carries the old ones. Either way a date change keeps the window (owner, 2026-11-25).
            var newTargetDate = dto.TargetDate ?? old.TargetDate;
            // A booking linked here without a date brings the parent's day, unless the visit already has a day ahead (R2).
            if (!dto.TargetDate.HasValue && linkBooking?.PreferredDate != null && linkBooking.PreferredDate.Value.Date >= Pkt.Today().Date
                && (old.TargetDate == null || old.TargetDate.Value.Date < Pkt.Today().Date))
                newTargetDate = linkBooking.PreferredDate.Value.Date;
            var visitDateMoved = newTargetDate?.Date != old.TargetDate?.Date;
            bool visitScheduled; TimeSpan? visitWs; int visitWm; string? visitArea;
            if (dto.IsScheduledVisit.HasValue)
            {
                visitScheduled = dto.IsScheduledVisit.Value;
                // A home booking is always a scheduled visit (same rule as Create).
                if (!visitScheduled && homeBookingId.HasValue)
                    visitScheduled = await _db.Bookings.AnyAsync(b => b.Id == homeBookingId.Value && b.Type == "HomeBooked");
                var visitErr = VaccineAPI.Services.VisitStatus.Validate(visitScheduled, newTargetDate, dto.WindowStart, dto.WindowMinutes, dto.Area,
                    visitDateMoved && newTargetDate.HasValue && newTargetDate.Value.Date < Pkt.Today().Date, Pkt.Today(),
                    out visitWs, out visitWm, out visitArea);
                if (visitErr != null)
                    return Ok(new { IsSuccess = false, Message = visitErr });
                if (!visitScheduled) { visitWs = null; visitArea = null; }
            }
            else
            {
                visitScheduled = old.IsScheduledVisit || (linkBooking != null && linkBooking.Type == "HomeBooked");
                visitWs        = old.WindowStart;
                visitWm        = old.WindowMinutes;
                visitArea      = old.Area;
            }
            // The tie-break order belongs to the old day and time slot; reset it when either moves.
            int? visitOrder = visitScheduled && !visitDateMoved && visitWs == old.WindowStart ? old.VisitOrder : null;
            var visitTimeMoved = visitDateMoved || visitWs != old.WindowStart;
            // The Reassign sheet shows the guidelines, so an emptied field there means "none". Other callers send
            // nothing or blank to keep them.
            var newNotes = !string.IsNullOrEmpty(dto.Notes) || (dto.Notes != null && dto.IsScheduledVisit.HasValue) ? dto.Notes : old.Notes;
            var actorType = dto.RequestingManagerId.HasValue ? "MANAGER" : "DOCTOR";
            var actorId = dto.RequestingManagerId ?? old.DoctorId;

            // Same PA: "reassign" means another date or time (owner, 2026-12-28). The assignment is edited in place,
            // so its vaccines, invoice and history stay on one row.
            if (dto.NewPaId == old.PersonalAssistantId)
            {
                if (!visitTimeMoved && linkBooking == null && visitScheduled == old.IsScheduledVisit
                    && visitArea == old.Area && visitWm == old.WindowMinutes && (newNotes ?? "") == (old.Notes ?? ""))
                    return Ok(new { IsSuccess = false, Message = "This PA already has the assignment. Pick a different PA, or change the date or time." });

                var was = VisitText(old);
                old.TargetDate       = newTargetDate?.Date;
                old.IsScheduledVisit = visitScheduled;
                old.WindowStart      = visitWs;
                old.WindowMinutes    = (short)visitWm;
                old.Area             = visitArea;
                old.VisitOrder       = visitOrder;
                old.Notes            = newNotes;
                if (linkBooking != null) old.BookingId = linkBooking.Id;
                if (visitTimeMoved)
                    await VaccineAPI.Services.VisitFollowThrough.CloseRefusals(_db, old, VaccineAPI.Services.VisitFollowThrough.RefusalMoved,
                        actorType, actorId, "Refusal report closed: the visit moved to another day or time");
                VaccineAPI.Services.AssignmentAudit.Add(_db, "VisitEdited", old, actorType, actorId,
                    $"Visit changed from {was} to {VisitText(old)}, same PA", dto.Reason);
                await NotifyVisitChanged(old, was, VisitText(old));
                if (linkBooking != null && linkBooking.Status == "Pending")
                    await VaccineAPI.Services.VisitFollowThrough.ConfirmBooking(_db, linkBooking, dto.BookingDoctorComment, old.TargetDate);
                try { await _db.SaveChangesAsync(); }
                catch (Exception ex)
                {
                    return Ok(new { IsSuccess = false, Message = ex.InnerException?.Message ?? ex.Message });
                }
                return Ok(new { IsSuccess = true, ResponseData = new { NewAssignmentId = old.Id, SamePa = true } });
            }

            // The outgoing PA's "refused at home" report ends with their assignment. Left open, approving it later
            // would un-give the new PA's vaccines through the invoice link the old row keeps.
            await VaccineAPI.Services.VisitFollowThrough.CloseRefusals(_db, old, VaccineAPI.Services.VisitFollowThrough.RefusalReassigned,
                actorType, actorId, "Refusal report closed: the visit was reassigned");

            // Cancel the old one
            old.IsCancelled  = true;
            old.CancelledAt  = DateTime.UtcNow;
            old.CancelReason = "Reassigned to another PA";
            old.CancelledBy  = "REASSIGN";

            // Create new assignment for the new PA — carries the old assignment's
            // InvoiceSubmissionId FK forward directly (this assignment's invoice, no guessing)
            var newAssignment = new PAAssignment
            {
                DoctorId                    = old.DoctorId,
                ClinicId                    = old.ClinicId,
                PersonalAssistantId         = dto.NewPaId,
                ChildId                     = old.ChildId,
                Notes                       = newNotes,
                AssignedAt                  = DateTime.UtcNow,
                IsCompleted                 = false,
                ReassignedFromAssignmentId  = old.Id,
                InvoiceSubmissionId         = old.InvoiceSubmissionId,
                TargetDate                  = newTargetDate,
                BookingId                   = homeBookingId,
                // R6: a scheduled visit keeps its window/area/order on reassign unless the
                // caller edits them. An explicit completion does not carry (the new PA completes it).
                IsScheduledVisit            = visitScheduled,
                WindowStart                 = visitWs,
                WindowMinutes               = (short)visitWm,
                Area                        = visitArea,
                VisitOrder                  = visitOrder
            };

            _db.PAAssignments.Add(newAssignment);

            try { await _db.SaveChangesAsync(); }
            catch (Exception ex)
            {
                return Ok(new { IsSuccess = false, Message = ex.InnerException?.Message ?? ex.Message });
            }

            // Move every PAAssignmentSchedule row from the old assignment to the new one —
            // exact FK move, no date-window guessing. This is what makes "which schedules
            // does this assignment cover" survive a reassignment unchanged.
            var linksToMove = await _db.PAAssignmentSchedules
                .Where(l => l.AssignmentId == old.Id)
                .ToListAsync();
            foreach (var link in linksToMove)
                link.AssignmentId = newAssignment.Id;
            if (linksToMove.Count > 0)
                await _db.SaveChangesAsync();

            // Archive the outgoing PA's give/ungive/skip/unskip counts before resetting them
            // for the incoming PA. Without this, a reassigned dose's Schedule.*Count fields
            // carry the old PA's history forward — the new PA can get blocked by a "given/
            // ungiven twice" cap they never triggered themselves. One PaActivityLog row per
            // affected Schedule that actually has a non-zero count, so the old PA's history is
            // preserved (queryable via ArchivedGiveCount etc.) rather than just discarded.
            if (linksToMove.Count > 0)
            {
                var scheduleIds = linksToMove.Select(l => l.ScheduleId).ToList();
                var schedulesToReset = await _db.Schedules
                    .Where(s => scheduleIds.Contains(s.Id))
                    .ToListAsync();

                foreach (var s in schedulesToReset)
                {
                    // The doses still owed to the old PA move to the new PA: otherwise cash-in-hand
                    // and the collection task list keep crediting the old PA for this visit.
                    if (s.PaymentCollectorPaId == old.PersonalAssistantId && !s.IsPaymentCollected)
                        s.PaymentCollectorPaId = dto.NewPaId;

                    if (s.GiveCount == 0 && s.UngiveCount == 0 && s.SkipCount == 0 && s.UnskipCount == 0)
                        continue;

                    _db.PaActivityLogs.Add(new PaActivityLog
                    {
                        PaId = old.PersonalAssistantId,
                        DoctorId = old.DoctorId,
                        ClinicId = old.ClinicId,
                        PatientId = old.ChildId,
                        ActionCode = "ReassignCounterSnapshot",
                        Description = $"PA counters archived on reassignment away from schedule {s.Id}",
                        Notes = $"Give={s.GiveCount}, Ungive={s.UngiveCount}, Skip={s.SkipCount}, Unskip={s.UnskipCount}",
                        ArchivedGiveCount = s.GiveCount,
                        ArchivedUngiveCount = s.UngiveCount,
                        ArchivedSkipCount = s.SkipCount,
                        ArchivedUnskipCount = s.UnskipCount,
                        ActionDate = DateTime.UtcNow
                    });

                    s.GiveCount = 0;
                    s.UngiveCount = 0;
                    s.SkipCount = 0;
                    s.UnskipCount = 0;
                }

                await _db.SaveChangesAsync();
            }

            // Move the linked invoice's PaId to the new PA — exact, via the FK just carried
            // forward above, not a date-window guess.
            if (old.InvoiceSubmissionId.HasValue)
            {
                var invoiceToMove = await _db.InvoiceSubmissions.FindAsync(old.InvoiceSubmissionId.Value);
                // Only re-label an invoice that belongs wholly to the reassigned assignment (every
                // dose on it is among the pins just moved); a legacy invoice shared with another
                // assignment keeps its PA.
                var movedDoseIds = linksToMove.Select(l => l.ScheduleId).ToList();
                var invoiceSharedElsewhere = movedDoseIds.Count > 0
                    && await _db.Schedules.AnyAsync(x => x.InvoiceSubmissionId == old.InvoiceSubmissionId.Value && !movedDoseIds.Contains(x.Id));
                if (invoiceToMove != null && !invoiceSharedElsewhere)
                {
                    invoiceToMove.PaId = dto.NewPaId;
                    if (invoiceToMove.ClinicId == null && old.ClinicId.HasValue)
                        invoiceToMove.ClinicId = old.ClinicId;
                    _db.Entry(invoiceToMove).State = EntityState.Modified;
                    await _db.SaveChangesAsync();
                }
            }

            // Notify new PA by email (fire-and-forget)
            var pa = await _db.PersonalAssistant.FindAsync(dto.NewPaId);
            if (pa != null && !string.IsNullOrEmpty(pa.Email))
            {
                var reassignDoctor = await _db.Doctors.FirstOrDefaultAsync(d => d.Id == newAssignment.DoctorId);
                var reassignSender = EmailSenderResolver.Resolve(reassignDoctor, _db);
                string reassignEmailBody = await BuildAssignmentEmailBody(newAssignment.Id, pa.UserId, old.ChildId);
                _ = Task.Run(() => UserEmail.SendEmail(
                    pa.Email,
                    reassignEmailBody,
                    "New Patient Assignment",
                    sender: reassignSender
                ));
            }

            // Notify the PARENT that their vaccine coordinator has changed. Fires on every
            // reassignment (not just first assignment) — the parent needs to know who is
            // coordinating now. Same helper as Create; passes isReassignment for the wording.
            await NotifyParentOfAssignment(old.ChildId, dto.NewPaId, old.ClinicId, isReassignment: true,
                movedVisit: visitTimeMoved && visitScheduled && newTargetDate.HasValue ? VisitWhen(newAssignment) : null);
            if (linkBooking != null && linkBooking.Status == "Pending")
                await VaccineAPI.Services.VisitFollowThrough.ConfirmBooking(_db, linkBooking, dto.BookingDoctorComment, newAssignment.TargetDate);

            var reKid = await _db.Childs.FindAsync(old.ChildId);
            VaccineAPI.Services.NotifyHelper.Add(_db, "PaNewAssignment", "PA", dto.NewPaId, "New patient assigned",
                $"{reKid?.Name ?? "A patient"} has been reassigned to you: {await DoseListFor(newAssignment.Id)}.{WhereToLook(newAssignment)}", old.ChildId, old.ClinicId);
            if (old.PersonalAssistantId != dto.NewPaId)
                VaccineAPI.Services.NotifyHelper.Add(_db, "PaAssignmentRemoved", "PA", old.PersonalAssistantId, "Assignment reassigned",
                    $"{reKid?.Name ?? "A patient"} has been reassigned to another assistant.", old.ChildId, old.ClinicId);
            VaccineAPI.Services.AssignmentAudit.Add(_db, "Reassigned", newAssignment,
                dto.RequestingManagerId.HasValue ? "MANAGER" : "DOCTOR", dto.RequestingManagerId ?? old.DoctorId,
                $"Reassigned from PA {old.PersonalAssistantId} to PA {dto.NewPaId}", dto.Reason,
                new { fromAssignmentId = old.Id, fromPaId = old.PersonalAssistantId, toPaId = dto.NewPaId });
            await _db.SaveChangesAsync();

            return Ok(new { IsSuccess = true, ResponseData = new { NewAssignmentId = newAssignment.Id } });
        }

        // PATCH /api/PAAssignment/{id}/take-back
        // Doctor-only. The PA has given the vaccine but not collected money, and the doctor takes
        // the visit back to handle the payment personally (PA_TRACKING_MERGE_SPEC.md Q4):
        //   - the doses stay given (nothing is ungiven, no stock moves),
        //   - the PA stops being credited as collector for the unpaid doses (cash-in-hand and the
        //     collection task list stop counting them),
        //   - an invoice that belongs wholly to this assignment and is not yet confirmed loses its PA,
        //   - the assignment is closed (cancelled) and the PA is told.
        // Refused once any pinned dose has payment recorded (use Reassign or reverse), and when
        // nothing is given yet (a plain Cancel does that). One SaveChanges, so it is all-or-nothing.
        [HttpPatch("{id}/take-back")]
        public async Task<IActionResult> TakeBack(long id, [FromBody] TakeBackDto dto)
        {
            var asg = await _db.PAAssignments.FindAsync(id);
            if (asg == null)
                return Ok(new { IsSuccess = false, Message = "Assignment not found" });

            var doctor = await _db.Doctors.FirstOrDefaultAsync(d => d.Id == asg.DoctorId);
            if (doctor == null || !await VerifyCaller(dto.CallerUserId, dto.SecurityStamp) || dto.CallerUserId!.Value != doctor.UserId)
                return Ok(new { IsSuccess = false, Message = "Not authorised to take back this assignment." });

            if (asg.IsCompleted)
                return Ok(new { IsSuccess = false, Message = "Cannot take back a completed assignment" });
            if (asg.IsCancelled)
                return Ok(new { IsSuccess = false, Message = "Assignment is already cancelled" });
            if (asg.IsCashConfirmedByDoctor)
                return Ok(new { IsSuccess = false, Message = "Cash is already confirmed for this assignment. Changes go through an Amendment." });
            var doses = await _db.PAAssignmentSchedules
                .Where(l => l.AssignmentId == asg.Id)
                .Join(_db.Schedules, l => l.ScheduleId, s => s.Id, (l, s) => s)
                .ToListAsync();

            if (!doses.Any(s => s.IsDone))
                return Ok(new { IsSuccess = false, Message = "Nothing is given yet, so use Cancel instead of Take it back." });
            if (doses.Any(s => s.IsPaymentCollected))
                return Ok(new { IsSuccess = false, Message = "Payment is already recorded, so this visit cannot be taken back. Reassign it to another PA, or reverse the visit." });

            var paId = asg.PersonalAssistantId;
            var uncredited = 0;
            foreach (var s in doses)
            {
                if (s.PaymentCollectorPaId == paId)
                {
                    s.PaymentCollectorPaId = null;
                    uncredited++;
                }
            }

            // An invoice is re-labelled only when every dose on it belongs to this assignment and the
            // doctor has not confirmed it; a legacy invoice shared with another assignment keeps its PA.
            var doseIds = doses.Select(s => s.Id).ToList();
            var invoiceIds = doses.Where(s => s.InvoiceSubmissionId.HasValue).Select(s => s.InvoiceSubmissionId!.Value).Distinct().ToList();
            var invoicesRelabelled = 0;
            foreach (var invId in invoiceIds)
            {
                var shared = await _db.Schedules.AnyAsync(x => x.InvoiceSubmissionId == invId && !doseIds.Contains(x.Id));
                var inv = await _db.InvoiceSubmissions.FindAsync(invId);
                if (inv != null && !shared && !inv.IsConfirmedByDoctor && inv.PaId == paId)
                {
                    inv.PaId = null;
                    invoicesRelabelled++;
                }
            }

            asg.IsCancelled = true;
            asg.CancelledAt = DateTime.UtcNow;
            asg.CancelReason = "Taken back by the doctor" + (string.IsNullOrWhiteSpace(dto.Reason) ? "" : ": " + dto.Reason);
            asg.CancelledBy = "TAKEBACK";
            await VaccineAPI.Services.VisitFollowThrough.CloseRefusals(_db, asg, VaccineAPI.Services.VisitFollowThrough.RefusalClosed,
                "DOCTOR", asg.DoctorId, "Refusal report closed: the doctor took the visit back");

            VaccineAPI.Services.AssignmentAudit.Add(_db, "TakenBack", asg, "DOCTOR", asg.DoctorId,
                $"Taken back from PA {paId}: doses stay given, doctor collects", dto.Reason,
                new { paId, dosesUncredited = uncredited, invoicesRelabelled });

            var kid = await _db.Childs.FindAsync(asg.ChildId);
            VaccineAPI.Services.NotifyHelper.Add(_db, "PaAssignmentRemoved", "PA", paId, "Visit taken back",
                $"The doctor has taken back {kid?.Name ?? "a patient"}'s visit and will handle the payment.", asg.ChildId, asg.ClinicId);

            try { await _db.SaveChangesAsync(); }
            catch (Exception ex)
            {
                return Ok(new { IsSuccess = false, Message = ex.InnerException?.Message ?? ex.Message });
            }
            return Ok(new { IsSuccess = true, ResponseData = new { DosesUncredited = uncredited, InvoicesRelabelled = invoicesRelabelled } });
        }

        // GET /api/PAAssignment/{id}/history?requestingManagerId=
        // The assignment's audit trail: log rows written at each action (reassign, cancel, take back,
        // reverse, create) merged with events rebuilt from record timestamps (given, invoiced,
        // confirmed). "derived" rows are not audit entries: they carry no reason and no actor name
        // beyond what the record holds. Follows the reassigned-from chain so a reassigned
        // assignment shows its whole history. A manager never receives invoice/payment/cash events.
        [HttpGet("{id}/history")]
        public async Task<IActionResult> GetHistory(long id, [FromQuery] long? requestingManagerId = null)
        {
            var asg = await _db.PAAssignments.FindAsync(id);
            if (asg == null)
                return Ok(new { IsSuccess = false, Message = "Assignment not found" });

            if (requestingManagerId.HasValue)
            {
                var perm = await _db.ManagerPermissions.FirstOrDefaultAsync(p => p.ManagerId == requestingManagerId.Value);
                if (perm == null || !perm.ViewPaAssignmentStatus)
                    return Ok(new { IsSuccess = false, Message = "You do not have permission to view PA assignments." });
                if (asg.ClinicId.HasValue && !await _db.ManagerAccess.AnyAsync(a => a.ManagerId == requestingManagerId.Value && a.ClinicId == asg.ClinicId.Value))
                    return Ok(new { IsSuccess = false, Message = "This assignment's clinic is outside your access." });
            }

            var chain = new List<long> { asg.Id };
            var cursor = asg;
            while (cursor.ReassignedFromAssignmentId.HasValue && chain.Count < 20)
            {
                chain.Add(cursor.ReassignedFromAssignmentId.Value);
                cursor = await _db.PAAssignments.FindAsync(cursor.ReassignedFromAssignmentId.Value);
                if (cursor == null) break;
            }

            var entries = VaccineAPI.Services.AssignmentAudit.Read(_db, asg.ChildId, chain);

            var dosesQ = await _db.PAAssignmentSchedules.Where(l => l.AssignmentId == asg.Id)
                .Join(_db.Schedules, l => l.ScheduleId, s => s.Id, (l, s) => s)
                .Join(_db.Doses, s => s.DoseId, d => d.Id, (s, d) => new { s.Id, DoseId = d.Id, d.Name, s.IsDone, s.DoneAt, s.GivenByPaId, s.InvoiceSubmissionId })
                .ToListAsync();


            // Events rebuilt from record timestamps only fill gaps the log does not cover (actions
            // before the log existed). A logged entry always wins over its derived copy.
            var loggedGiven = new HashSet<long>(entries.Where(e => e.Action == "Given").SelectMany(e => e.ScheduleIds));
            var loggedInv = new HashSet<long>(entries.Where(e => e.Action == "Invoiced" && e.InvoiceId.HasValue).Select(e => e.InvoiceId!.Value));
            var loggedConf = new HashSet<long>(entries.Where(e => e.Action == "Confirmed" && e.InvoiceId.HasValue).Select(e => e.InvoiceId!.Value));

            foreach (var d in dosesQ.Where(x => x.IsDone && x.DoneAt.HasValue && !loggedGiven.Contains(x.Id)))
                entries.Add(new VaccineAPI.Services.AssignmentAudit.Entry { At = d.DoneAt!.Value, Actor = d.GivenByPaId.HasValue ? "PA" : "DOCTOR", ActorId = d.GivenByPaId ?? asg.DoctorId,
                    Action = "Given", Text = d.Name + " given", Source = "derived" });

            if (!requestingManagerId.HasValue)
            {
                var invIds = dosesQ.Where(x => x.InvoiceSubmissionId.HasValue).Select(x => x.InvoiceSubmissionId!.Value).Distinct().ToList();
                foreach (var inv in await _db.InvoiceSubmissions.Where(i => invIds.Contains(i.Id)).ToListAsync())
                {
                    if (!loggedInv.Contains(inv.Id))
                        entries.Add(new VaccineAPI.Services.AssignmentAudit.Entry { At = inv.SubmittedAt, Action = "Invoiced", Text = "Invoice " + inv.Id + " created, " + inv.TotalAmount.ToString("0"), Source = "derived" });
                    if (inv.IsConfirmedByDoctor && inv.ConfirmedAt.HasValue && !loggedConf.Contains(inv.Id))
                        entries.Add(new VaccineAPI.Services.AssignmentAudit.Entry { At = inv.ConfirmedAt.Value, Actor = "DOCTOR", ActorId = asg.DoctorId, Action = "Confirmed", Text = "Invoice " + inv.Id + " confirmed", Source = "derived" });
                    // Cash handover is recorded on the invoice only as a timestamp (the handover row
                    // is per PA, not per child), so it is always a derived line.
                    if (inv.HandoverDoneAt.HasValue)
                        entries.Add(new VaccineAPI.Services.AssignmentAudit.Entry { At = inv.HandoverDoneAt.Value, Actor = "PA", ActorId = asg.PersonalAssistantId, Action = "HandedOver", Text = "Invoice " + inv.Id + " cash handed over", Source = "derived", InvoiceId = inv.Id });
                }

                // The parent's own download of the invoice PDF (the only download the server stamps;
                // the PA/doctor first download is the "Invoiced" line above).
                var doseIds = dosesQ.Select(x => x.DoseId).Distinct().ToList();
                foreach (var pd in await _db.Invoices.Where(i => i.ChildId == asg.ChildId && i.ParentDownloadedAt != null
                                                                  && i.ParentDownloadedAt >= asg.AssignedAt && doseIds.Contains(i.DoseId)).ToListAsync())
                    entries.Add(new VaccineAPI.Services.AssignmentAudit.Entry { At = pd.ParentDownloadedAt!.Value, Actor = "PARENT", Action = "InvoiceDownloaded", Text = "invoice " + pd.InvoiceId + " downloaded by parent", Source = "derived" });
            }
            else
            {
                // Q7: managers never see invoice, payment or cash events.
                var hidden = new[] { "Invoiced", "Confirmed", "PaymentRecorded", "PaymentVerified", "MarkedDone", "TakenBack" };
                entries = entries.Where(e => !hidden.Contains(e.Action)).ToList();
            }

            // Dose names for folded per-dose lines, and the actor's name on every line.
            var allIds = entries.SelectMany(e => e.ScheduleIds).Distinct().ToList();
            var doseNames = await _db.Schedules.Where(s => allIds.Contains(s.Id))
                .Join(_db.Doses, s => s.DoseId, d => d.Id, (s, d) => new { s.Id, d.Name })
                .ToDictionaryAsync(x => x.Id, x => x.Name);
            var paIds = entries.Where(e => e.Actor == "PA").Select(e => e.ActorId).Distinct().ToList();
            var mgrIds = entries.Where(e => e.Actor == "MANAGER").Select(e => e.ActorId).Distinct().ToList();
            var docIds = entries.Where(e => e.Actor == "DOCTOR").Select(e => e.ActorId).Distinct().ToList();
            var paNames = await _db.PersonalAssistant.Where(p => paIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Name);
            var mgrNames = await _db.Manager.Where(m => mgrIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.Name);
            var docNames = await _db.Doctors.Where(d => docIds.Contains(d.Id))
                .ToDictionaryAsync(d => d.Id, d => string.IsNullOrWhiteSpace(d.DisplayName) ? "Dr. " + d.FirstName : d.DisplayName);
            foreach (var e in entries)
            {
                string? n = null;
                if (e.Actor == "PA") paNames.TryGetValue(e.ActorId, out n);
                else if (e.Actor == "MANAGER") mgrNames.TryGetValue(e.ActorId, out n);
                else if (e.Actor == "DOCTOR") docNames.TryGetValue(e.ActorId, out n);
                e.ActorName = n ?? "";
            }

            var ordered = VaccineAPI.Services.AssignmentAudit.FoldPerDose(entries.OrderBy(e => e.At).ToList(), doseNames);
            return Ok(new { IsSuccess = true, ResponseData = ordered });
        }

        // Inserts an in-app PARENT notification announcing who is coordinating the child's
        // vaccines. Reused by Create (first assignment) and Reassign (PA swap). Phone is read
        // live from the PA's linked User (PersonalAssistant has no phone field of its own);
        // the PA photo is delivered via ProfileImage on the PA record and rendered by VacParent.
        // movedVisit: the home visit's new day and time, when the reassign changed it.
        private async Task NotifyParentOfAssignment(long childId, long paId, long? clinicId, bool isReassignment = false, string? movedVisit = null)
        {
            var child = await _db.Childs.Include(c => c.User)
                                        .FirstOrDefaultAsync(c => c.Id == childId);
            var assignedPa = await _db.PersonalAssistant.Include(p => p.User)
                                        .FirstOrDefaultAsync(p => p.Id == paId);
            if (child?.User == null || assignedPa == null)
                return;

            var paPhone = assignedPa.User?.MobileNumber ?? "";
            var paCountryCode = assignedPa.User?.CountryCode ?? "";
            var lead = isReassignment
                ? $"{assignedPa.Name} is now your vaccine companion for {child.Name}'s upcoming vaccines."
                : $"{assignedPa.Name} will be your vaccine companion for {child.Name}'s upcoming vaccines.";

            _db.Notifications.Add(new Notification
            {
                Type            = "PaAssigned",
                RecipientType   = "PARENT",
                RecipientId     = child.UserId,          // the parent's User.Id
                ChildId         = child.Id,
                ClinicId        = clinicId,
                Title           = isReassignment ? "Your vaccine companion has changed" : "Your vaccine companion",
                Message         = lead + (movedVisit == null ? "" : $" The home visit is now on {movedVisit}.")
                                       + (string.IsNullOrEmpty(paPhone) ? "" : $" You can reach them at {paPhone}."),
                PaName          = assignedPa.Name,
                PaPhone         = paPhone,
                PaPhoneWhatsApp = ToWhatsAppNumber(paPhone, paCountryCode),
                PaProfileImage  = assignedPa.ProfileImage,   // filename; VacParent prefixes RESOURCE_URL
                IsRead          = false,
                CreatedAt       = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();
        }

        // A future-dated job (visit or clinic) sits under Upcoming until its day (PA_ASSIGNMENTS_THREE_TABS_SPEC),
        // so name the day. No tab name here: older app versions have different tabs.
        private static string WhereToLook(PAAssignment a) =>
            a.TargetDate.HasValue && a.TargetDate.Value.Date > Pkt.Today()
                ? $" Visit is on {a.TargetDate.Value:ddd dd MMM}. Open Assignments to see it."
                : " Open Assignments to see the visit.";

        // Comma-separated dose names pinned to an assignment, for push/notification text.
        private async Task<string> DoseListFor(long assignmentId)
        {
            var names = await (
                from pas in _db.PAAssignmentSchedules
                join s in _db.Schedules on pas.ScheduleId equals s.Id
                join d in _db.Doses on s.DoseId equals d.Id
                where pas.AssignmentId == assignmentId
                select d.Name
            ).ToListAsync();
            return names.Count > 0 ? string.Join(", ", names) : "vaccination";
        }

        // Builds the plain-text body for the PA-assignment email (Create + Reassign both use
        // this). Names the child and doses instead of the old generic "a patient has been
        // assigned to you" text, and appends a 24-hour magic link straight to this assignment's
        // card in VacDoc (PaAssignmentLinkToken) — read-only auto-login, no write action is ever
        // reachable from an email link.
        private async Task<string> BuildAssignmentEmailBody(long assignmentId, long paUserId, long childId)
        {
            var child = await _db.Childs.Include(c => c.User).FirstOrDefaultAsync(c => c.Id == childId);
            string childName = child?.Name ?? "a patient";

            var doseNames = await (
                from pas in _db.PAAssignmentSchedules
                join s in _db.Schedules on pas.ScheduleId equals s.Id
                join d in _db.Doses on s.DoseId equals d.Id
                where pas.AssignmentId == assignmentId
                select d.Name
            ).ToListAsync();
            string doseList = doseNames.Count > 0 ? string.Join(", ", doseNames) : "vaccination";

            var assignmentRow = await _db.PAAssignments.FindAsync(assignmentId);
            string targetDateLine = assignmentRow?.TargetDate != null
                ? "\nTarget date: " + assignmentRow.TargetDate.Value.ToString("dd MMM yyyy")
                : "";

            string token = PaAssignmentLinkToken.Generate(paUserId, assignmentId, LinkLoginSecret());
            string link = "https://doctor.vaccinationcentre.com/members/pa/assignments?t=" + Uri.EscapeDataString(token) + "&aid=" + assignmentId;

            // Same digits GetByPA already sends as ParentWhatsApp for the in-app WhatsApp
            // button — wrapped here as a wa.me link since an email can't use the app-scheme
            // (whatsapp://) or web.whatsapp.com paths the frontend uses instead.
            string parentWhatsAppLine = "";
            if (child?.User != null)
            {
                string parentWhatsAppDigits = ToWhatsAppNumber(child.User.MobileNumber, child.User.CountryCode);
                if (!string.IsNullOrEmpty(parentWhatsAppDigits))
                    parentWhatsAppLine = $"\nMessage parent on WhatsApp: https://wa.me/{parentWhatsAppDigits}";
            }

            return $"A patient has been assigned to you: {childName}, {doseList}.{targetDateLine}\n\n" +
                   $"View assignment: {link}" +
                   parentWhatsAppLine + "\n" +
                   "(link valid for 24 hours)";
        }

        // Normalise a locally-stored mobile to wa.me international format: digits only, no
        // leading 0, country code prefixed once. Stored numbers here are typically local
        // ("03001234567") with CountryCode held separately ("92"). Returns "" if there's no
        // usable number so the frontend can hide the WhatsApp button.
        private static string ToWhatsAppNumber(string phone, string countryCode)
        {
            if (string.IsNullOrWhiteSpace(phone))
                return "";

            var digits = new string(phone.Where(char.IsDigit).ToArray());
            var cc = new string((countryCode ?? "").Where(char.IsDigit).ToArray());

            digits = digits.TrimStart('0');
            if (digits.Length == 0)
                return "";

            // Already prefixed with the country code (number stored in international form)?
            if (!string.IsNullOrEmpty(cc) && digits.StartsWith(cc))
                return digits;

            return (string.IsNullOrEmpty(cc) ? "" : cc) + digits;
        }

        // GET /api/PAAssignment/clinic/{clinicId}
        [HttpGet("clinic/{clinicId}")]
        public async Task<IActionResult> GetPAsForClinic(long clinicId)
        {
            // Fetch PaAccess rows first, then look up PAs in memory — avoids EF Join+Where MySQL alias bug
            var paIds = await _db.PaAccess
                .Where(a => a.ClinicId == clinicId)
                .Select(a => a.PersonalAssistantId)
                .Distinct()
                .ToListAsync();

            var pas = await _db.PersonalAssistant
                .Where(p => paIds.Contains(p.Id) && p.IsActive)
                .Select(p => new { p.Id, p.Name, p.Email, p.IsActive })
                .ToListAsync();

            return Ok(new { IsSuccess = true, ResponseData = pas });
        }

        // PATCH /api/PAAssignment/{id}/target-date
        // Doctor-only: set/change/clear the target date on an existing assignment — the
        // in-place edit from PA Assignment Tracking's "No date set" pill, for assignments
        // that were created without one (or need a correction) after the fact.
        [HttpPatch("{id}/target-date")]
        public async Task<IActionResult> SetTargetDate(long id, [FromBody] SetTargetDateDto dto)
        {
            var assignment = await _db.PAAssignments.FindAsync(id);
            if (assignment == null)
                return Ok(new { IsSuccess = false, Message = "Assignment not found" });

            if (assignment.DoctorId != dto.DoctorId)
                return Ok(new { IsSuccess = false, Message = "Not authorised" });

            var oldTarget = assignment.TargetDate;
            assignment.TargetDate = dto.TargetDate;
            VaccineAPI.Services.AssignmentAudit.Add(_db, "TargetDateSet", assignment, "DOCTOR", assignment.DoctorId,
                "Target date " + (oldTarget.HasValue ? oldTarget.Value.ToString("dd MMM yyyy") + " to " : "set to ")
                + (dto.TargetDate.HasValue ? dto.TargetDate.Value.ToString("dd MMM yyyy") : "none"));
            if (oldTarget?.Date != dto.TargetDate?.Date && !assignment.IsCompleted && !assignment.IsCancelled)
            {
                await NotifyVisitChanged(assignment,
                    oldTarget.HasValue ? oldTarget.Value.ToString("dd MMM") : "no date",
                    dto.TargetDate.HasValue ? dto.TargetDate.Value.ToString("dd MMM") : "no date");
                await VaccineAPI.Services.VisitFollowThrough.CloseRefusals(_db, assignment, VaccineAPI.Services.VisitFollowThrough.RefusalMoved,
                    "DOCTOR", assignment.DoctorId, "Refusal report closed: the visit moved to another day");
            }

            try { await _db.SaveChangesAsync(); }
            catch (Exception ex)
            {
                return Ok(new { IsSuccess = false, Message = ex.InnerException?.Message ?? ex.Message });
            }

            return Ok(new { IsSuccess = true });
        }

        // POST /api/PAAssignment
        [HttpPost]
        public async Task<IActionResult> Create([FromBody] CreateAssignmentDto dto)
        {
            try
            {
                if (dto.RequestingManagerId.HasValue)
                {
                    // Manager-initiated create (vaccine.page.ts's ASSIGN PA, Manager view) — fenced
                    // the same way Reassign's manager path is: permission flag + clinic access,
                    // not the doctor-ownership check below (Manager never has CallerUserId==doctor.UserId).
                    var managerPerm = await _db.ManagerPermissions.FirstOrDefaultAsync(p => p.ManagerId == dto.RequestingManagerId.Value);
                    if (managerPerm == null || !managerPerm.AssignPaToPatient)
                        return Ok(new { IsSuccess = false, Message = "You do not have permission to assign a PA." });

                    if (dto.ClinicId.HasValue)
                    {
                        var hasAccess = await _db.ManagerAccess.AnyAsync(a =>
                            a.ManagerId == dto.RequestingManagerId.Value && a.ClinicId == dto.ClinicId.Value);
                        if (!hasAccess)
                            return Ok(new { IsSuccess = false, Message = "This clinic is outside your access." });
                    }
                }
                else
                {
                    // Both current doctor callers (bookings.page.ts, vaccine.page.ts) create on
                    // behalf of the doctor whose session they're in — verify the caller actually
                    // owns DoctorId rather than trusting it as sent.
                    var doctor = await _db.Doctors.FirstOrDefaultAsync(d => d.Id == dto.DoctorId);
                    if (doctor == null || !await VerifyCaller(dto.CallerUserId, dto.SecurityStamp) || dto.CallerUserId!.Value != doctor.UserId)
                        return Ok(new { IsSuccess = false, Message = "Not authorised to create this assignment." });
                }

                // Each press of the person icon creates its OWN assignment for ONE vaccine group.
                // A child may have many open assignments, even to the same PA; they are never
                // merged (PA_MULTI_ASSIGNMENT_SPEC.md). The only thing that blocks a new one is a
                // dose that an OPEN assignment already pins — a dose has exactly one owner.
                var requestedIds = (dto.ScheduleIds ?? new List<long>())
                    .Concat(dto.GroupScheduleIds ?? new List<long>()).Distinct().ToList();
                if (requestedIds.Count > 0)
                {
                    var holdersQuery = (from l in _db.PAAssignmentSchedules
                                        join a in _db.PAAssignments on l.AssignmentId equals a.Id
                                        where requestedIds.Contains(l.ScheduleId) && a.ChildId == dto.ChildId
                                              && !a.IsCancelled && !a.IsCashConfirmedByDoctor
                                        orderby a.AssignedAt descending
                                        select a);
                    // No auto-close here. An open holder with nothing given is usually a visit the PA
                    // simply hasn't done yet, not a dead one; closing it silently stole the first PA's
                    // work on a second assign (booking twins, 2026-12-01). Ungive already closes emptied
                    // visits via VisitReversal; anything else is moved with Reassign or Cancel.
                    var holder = await holdersQuery.FirstOrDefaultAsync();
                    if (holder != null)
                    {
                        var holderPa = await _db.PersonalAssistant.FindAsync(holder.PersonalAssistantId);
                        var holderName = holderPa?.Name ?? "another PA";
                        // Not started = nothing given on it and no invoice: the client offers Reassign
                        // instead of sending the doctor to Payment Reconciliation.
                        var holderStarted = holder.InvoiceSubmissionId.HasValue
                            || await (from l in _db.PAAssignmentSchedules
                                      join s in _db.Schedules on l.ScheduleId equals s.Id
                                      where l.AssignmentId == holder.Id && s.IsDone
                                      select l.Id).AnyAsync();
                        return Ok(new
                        {
                            IsSuccess = false,
                            Message = $"This vaccine group is already assigned to {holderName}. Cancel or reassign that assignment instead.",
                            BlockedByAssignment = true,
                            BlockingStarted = holderStarted,
                            BlockingTargetDate = holder.TargetDate.HasValue ? holder.TargetDate.Value.ToString("ddd dd MMM") : null,
                            BlockingAssignmentId = holder.Id,
                            BlockingPaId = holder.PersonalAssistantId,
                            BlockingPaName = holderName,
                            BlockingAssignedDate = holder.AssignedAt.AddHours(Pkt.OffsetHours).ToString("dd MMM yyyy"),
                            BlockingClinicId = holder.ClinicId,
                            BlockingHasInvoice = holder.InvoiceSubmissionId.HasValue,
                            BlockingInvoiceSubmissionId = holder.InvoiceSubmissionId,
                            AlreadyConfirmedButUnsynced = false,
                            BlockingConfirmedAt = (DateTime?)null
                        });
                    }
                }
                // Which home booking is this visit for? The caller's own BookingId wins. A caller that named none
                // gets the child's nearest pending one, with the parent's date when no date was sent
                // (PA_ASSIGN_FIXES_SPEC.md R2). Resolved here because the date decides which doses may be given.
                var bookingFoundHere = false;
                if (!dto.BookingId.HasValue && dto.NoBooking != true)
                {
                    var found = await VaccineAPI.Services.VisitFollowThrough.BookingFor(_db, dto.ChildId, requestedIds, dto.TargetDate, Pkt.Today());
                    if (found != null)
                    {
                        dto.BookingId = found.Id;
                        bookingFoundHere = true;
                        if (!dto.TargetDate.HasValue && found.PreferredDate.HasValue && found.PreferredDate.Value.Date >= Pkt.Today().Date)
                            dto.TargetDate = found.PreferredDate.Value.Date;
                    }
                }

                // A dose may be handed to a PA only if it can legally be given on the visit's target date
                // (DoseEligibility = the give-time age/gap rules; a PA has no override there). Due date is
                // not the test: due 10 Jan assigned for 3 Jan is fine when 3 Jan is inside the window.
                // Doses that fail are left unpinned; the assignment is refused only when nothing is
                // givable and the clicked group has no already-given dose to collect on.
                var skippedDoseMessages = new List<string>();
                if (dto.ScheduleIds != null && dto.ScheduleIds.Count > 0)
                {
                    var visitDay = (dto.TargetDate ?? Pkt.Today()).Date;
                    var undoneForGate = await _db.Schedules
                        .Where(x => dto.ScheduleIds.Contains(x.Id) && x.ChildId == dto.ChildId && x.IsDone == false)
                        .ToListAsync();
                    var okIds = new List<long>();
                    foreach (var sch in undoneForGate)
                    {
                        var gate = VaccineAPI.Services.DoseEligibility.CanGiveOn(_db, sch, visitDay);
                        if (gate.Ok) okIds.Add(sch.Id); else skippedDoseMessages.Add(gate.Message!);
                    }
                    if (skippedDoseMessages.Count > 0)
                    {
                        var groupHasGiven = (dto.GroupScheduleIds ?? new List<long>()).Count > 0
                            && await _db.Schedules.AnyAsync(x => dto.GroupScheduleIds!.Contains(x.Id) && x.ChildId == dto.ChildId && x.IsDone);
                        if (okIds.Count == 0 && !groupHasGiven)
                            return Ok(new { IsSuccess = false, DoseNotGivable = true,
                                Message = "Can't assign for " + visitDay.ToString("dd-MM-yyyy") + ": " + string.Join(" ", skippedDoseMessages) });
                        dto.ScheduleIds = okIds;
                    }
                }
                if (dto.BookingId.HasValue
                    && await _db.PAAssignments.AnyAsync(a => a.BookingId == dto.BookingId && !a.IsCancelled))
                    return Ok(new { IsSuccess = false, Message = "This booking already has a PA assignment." });

                // PA Daily Route: a home booking makes the assignment a scheduled visit automatically;
                // otherwise only the explicit flag does. Nothing is inferred from date/window/area.
                var scheduled = dto.IsScheduledVisit == true;
                if (!scheduled && dto.BookingId.HasValue)
                    scheduled = await _db.Bookings.AnyAsync(b => b.Id == dto.BookingId.Value && b.Type == "HomeBooked");
                var visitErr = VaccineAPI.Services.VisitStatus.Validate(scheduled, dto.TargetDate, dto.WindowStart, dto.WindowMinutes,
                    dto.Area, true, Pkt.Today(), out var visitWs, out var visitWm, out var visitArea);
                // The booking was the server's own guess, so it must not turn a request that used to work into an
                // error (a back-dated assignment): keep the link, drop the home-visit flag.
                if (visitErr != null && bookingFoundHere && dto.IsScheduledVisit != true)
                {
                    scheduled = false;
                    visitErr = VaccineAPI.Services.VisitStatus.Validate(false, dto.TargetDate, dto.WindowStart, dto.WindowMinutes,
                        dto.Area, true, Pkt.Today(), out visitWs, out visitWm, out visitArea);
                }
                if (visitErr != null)
                    return Ok(new { IsSuccess = false, Message = visitErr });

                var assignment = new PAAssignment
                {
                    DoctorId            = dto.DoctorId,
                    ClinicId            = dto.ClinicId,
                    PersonalAssistantId = dto.PersonalAssistantId,
                    ChildId             = dto.ChildId,
                    Notes               = dto.Notes ?? "",
                    AssignedAt          = DateTime.UtcNow,
                    IsCompleted         = false,
                    IsCancelled         = false,
                    IsAutoCreated       = false,
                    CreatedByManagerId  = dto.RequestingManagerId,
                    TargetDate          = dto.TargetDate,
                    BookingId           = dto.BookingId,
                    IsScheduledVisit    = scheduled,
                    WindowStart         = scheduled ? visitWs : null,
                    WindowMinutes       = (short)visitWm,
                    Area                = scheduled ? visitArea : null
                };

                _db.PAAssignments.Add(assignment);
                await _db.SaveChangesAsync();

                // Pin the date-group's undone schedules to this assignment now, at creation
                // time — single source of truth for "which doses does this assignment cover."
                // No later re-inference; an extra dose given mid-visit gets appended by
                // ScheduleController's LinkScheduleToAssignment, not guessed here. Re-validated
                // server-side (ChildId + still-undone) rather than trusting the client's list
                // blindly, in case the popup state went stale between open and confirm.
                if (dto.ScheduleIds != null && dto.ScheduleIds.Count > 0)
                {
                    var validScheduleIds = await _db.Schedules
                        .Where(s => dto.ScheduleIds.Contains(s.Id) && s.ChildId == dto.ChildId && s.IsDone == false)
                        .Select(s => s.Id)
                        .ToListAsync();

                    foreach (var sid in validScheduleIds)
                    {
                        _db.PAAssignmentSchedules.Add(new PAAssignmentSchedule
                        {
                            AssignmentId = assignment.Id,
                            ScheduleId = sid
                        });
                    }
                    if (validScheduleIds.Count > 0)
                        await _db.SaveChangesAsync();
                }

                // The clicked group's GIVEN doses (e.g. the doctor gave them and downloaded the invoice
                // before assigning a PA to collect): the doctor's click is the explicit scope, so
                // they are pinned here and the PA becomes their collector. Doses already on a
                // doctor-confirmed invoice belong to a closed visit and are left out. An unclaimed
                // (no PA) unconfirmed invoice is adopted only when ALL its doses are in this group;
                // an invoice that also covers another group is never adopted.
                int excludedStaleDoses = 0;
                long? bookingConfirmedId = null;
                bool spanningInvoiceNotAdopted = false;
                var clickedGroupIds = dto.GroupScheduleIds ?? new List<long>();
                if (clickedGroupIds.Count > 0)
                {
                    var givenInGroup = await _db.Schedules
                        .Where(s => clickedGroupIds.Contains(s.Id) && s.ChildId == dto.ChildId && s.IsDone)
                        .ToListAsync();
                    var groupInvoiceIds = givenInGroup.Where(s => s.InvoiceSubmissionId.HasValue)
                        .Select(s => s.InvoiceSubmissionId!.Value).Distinct().ToList();
                    var groupInvoices = await _db.InvoiceSubmissions
                        .Where(i => groupInvoiceIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id);
                    var pinnedInvoiceIds = new HashSet<long>();
                    var pa = await _db.PersonalAssistant.FindAsync(dto.PersonalAssistantId);
                    var paName = pa?.Name ?? "PA";

                    foreach (var s in givenInGroup)
                    {
                        InvoiceSubmission? inv = null;
                        if (s.InvoiceSubmissionId.HasValue) groupInvoices.TryGetValue(s.InvoiceSubmissionId.Value, out inv);
                        if (inv != null && inv.IsConfirmedByDoctor) { excludedStaleDoses++; continue; }
                        if (!_db.PAAssignmentSchedules.Any(l => l.AssignmentId == assignment.Id && l.ScheduleId == s.Id))
                            _db.PAAssignmentSchedules.Add(new PAAssignmentSchedule { AssignmentId = assignment.Id, ScheduleId = s.Id });
                        if (!s.IsPaymentCollected && s.PaymentCollectorPaId != dto.PersonalAssistantId)
                        {
                            s.PaymentCollectorPaId = dto.PersonalAssistantId;
                            _db.Entry(s).State = EntityState.Modified;
                        }
                        if (inv != null) pinnedInvoiceIds.Add(inv.Id);
                    }

                    foreach (var invId in pinnedInvoiceIds)
                    {
                        var inv = groupInvoices[invId];
                        if (inv.PaId != null) continue;                       // already belongs to a PA
                        var coversOtherGroup = await _db.Schedules.AnyAsync(x => x.InvoiceSubmissionId == invId && !clickedGroupIds.Contains(x.Id));
                        if (coversOtherGroup) { spanningInvoiceNotAdopted = true; continue; }
                        inv.PaId = dto.PersonalAssistantId;
                        inv.SubmittedByLabel = dto.RequestingManagerId.HasValue
                            ? "Manager/(" + paName + ")"
                            : "Doctor/(" + paName + ")";
                        if (inv.ClinicId == null && dto.ClinicId.HasValue)
                            inv.ClinicId = dto.ClinicId;
                        _db.Entry(inv).State = EntityState.Modified;
                    }
                    if (pinnedInvoiceIds.Count == 1 && !assignment.InvoiceSubmissionId.HasValue)
                    {
                        assignment.InvoiceSubmissionId = pinnedInvoiceIds.First();
                        _db.Entry(assignment).State = EntityState.Modified;
                    }
                    await _db.SaveChangesAsync();
                }

                // Assigning a PA for a pending booking confirms it and tells the parent. The booking is the one the
                // doctor named or the one found above. Never lets a booking problem fail the assignment.
                try
                {
                    var bookingToConfirm = dto.BookingId.HasValue
                        ? await _db.Bookings.FirstOrDefaultAsync(b => b.Id == dto.BookingId.Value && b.Status == "Pending")
                        : null;
                    if (bookingToConfirm != null)
                    {
                        await VaccineAPI.Services.VisitFollowThrough.ConfirmBooking(_db, bookingToConfirm, dto.BookingDoctorComment, dto.TargetDate);
                        await _db.SaveChangesAsync();
                        bookingConfirmedId = bookingToConfirm.Id;
                    }
                }
                catch (Exception)
                {
                    // booking confirmation is a courtesy step; the assignment itself already succeeded
                }

                // Fire-and-forget email
                var newPa = await _db.PersonalAssistant.FindAsync(dto.PersonalAssistantId);
                if (newPa != null && !string.IsNullOrEmpty(newPa.Email))
                {
                    var createDoctor = await _db.Doctors.FirstOrDefaultAsync(d => d.Id == dto.DoctorId);
                    var createSender = EmailSenderResolver.Resolve(createDoctor, _db);
                    string createEmailBody = await BuildAssignmentEmailBody(assignment.Id, newPa.UserId, dto.ChildId);
                    _ = Task.Run(() => UserEmail.SendEmail(
                        newPa.Email,
                        createEmailBody,
                        "New Patient Assignment",
                        sender: createSender
                    ));
                }

                // Notify the PARENT that a PA is now coordinating their child's vaccines.
                // In-app notification only (VacParent already polls parent notifications on
                // login). Kept synchronous — cheap DB row on the request's own _db context;
                // backgrounding it would race a disposed context.
                await NotifyParentOfAssignment(dto.ChildId, dto.PersonalAssistantId, dto.ClinicId);

                // Push to the PA (the Notification row is what triggers it).
                var createKid = await _db.Childs.FindAsync(dto.ChildId);
                var whereToLook = WhereToLook(assignment);
                VaccineAPI.Services.NotifyHelper.Add(_db, "PaNewAssignment", "PA", dto.PersonalAssistantId, "New patient assigned",
                    $"{createKid?.Name ?? "A patient"} has been assigned to you: {await DoseListFor(assignment.Id)}.{whereToLook}", dto.ChildId, dto.ClinicId);
                VaccineAPI.Services.AssignmentAudit.Add(_db, "Created", assignment,
                    dto.RequestingManagerId.HasValue ? "MANAGER" : "DOCTOR", dto.RequestingManagerId ?? dto.DoctorId,
                    $"Assigned to PA {dto.PersonalAssistantId}", null,
                    new { paId = dto.PersonalAssistantId, bookingId = dto.BookingId, targetDate = dto.TargetDate });
                await _db.SaveChangesAsync();

                return Ok(new { IsSuccess = true, ResponseData = new { assignment.Id, ExcludedStaleDoses = excludedStaleDoses, SpanningInvoiceNotAdopted = spanningInvoiceNotAdopted, BookingConfirmedId = bookingConfirmedId, SkippedDoses = skippedDoseMessages } });
            }
            catch (Exception ex)
            {
                Console.WriteLine("PAAssignmentController.Create failed: " + (ex.InnerException?.Message ?? ex.Message));
                return Ok(new { IsSuccess = false, Message = ex.InnerException?.Message ?? ex.Message });
            }
        }

        // Shared by MarkDone and CompleteVisit: PendingHandover state, audit row, and the invoice flag the
        // doctor's reconciliation reads. Caller saves.
        private async Task ApplyPendingHandover(PAAssignment assignment, string actorType, long actorId)
        {
            assignment.AssignmentStatus = "PendingHandover";
            assignment.HandoverDoneAt   = DateTime.UtcNow;
            VaccineAPI.Services.AssignmentAudit.Add(_db, "MarkedDone", assignment, actorType, actorId,
                "Marked done, cash to hand over to the doctor");

            // Flag the linked InvoiceSubmission so it shows as PendingHandover on reconciliation
            var inv = assignment.InvoiceSubmissionId.HasValue
                ? await _db.InvoiceSubmissions.FindAsync(assignment.InvoiceSubmissionId.Value)
                : null;
            if (inv != null)
            {
                inv.PendingHandover = true;
                inv.HandoverDoneAt  = DateTime.UtcNow;
                _db.Entry(inv).State = EntityState.Modified;
            }
        }

        // PATCH /api/PAAssignment/{id}/mark-done
        // PA marks assignment as done (payment collected) — transitions to PendingHandover state.
        // Doctor sees this row on Payment Reconciliation with "Pending Handover" flag.
        [HttpPatch("{id}/mark-done")]
        public async Task<IActionResult> MarkDone(long id, [FromQuery] long? paId = null)
        {
            var assignment = await _db.PAAssignments.FindAsync(id);
            if (assignment == null)
                return Ok(new { IsSuccess = false, Message = "Assignment not found." });

            if (assignment.IsCancelled)
                return Ok(new { IsSuccess = false, Message = "Assignment is cancelled." });

            if (assignment.AssignmentStatus == "PendingHandover" || assignment.IsCompleted)
                return Ok(new { IsSuccess = false, Message = "Assignment is already marked done." });

            if (paId.HasValue && assignment.PersonalAssistantId != paId.Value)
                return Ok(new { IsSuccess = false, Message = "You are not authorised to update this assignment." });

            // Payment gate: PA must have collected payment on at least one schedule pinned to this assignment
            var hasPayment = _db.PAAssignmentSchedules
                .Where(l => l.AssignmentId == assignment.Id)
                .Join(_db.Schedules, l => l.ScheduleId, s => s.Id, (l, s) => s)
                .Any(s => s.IsPaymentCollected == true);

            if (!hasPayment)
                return Ok(new { IsSuccess = false, Message = "Please record payment mode before marking done." });

            await ApplyPendingHandover(assignment, paId.HasValue ? "PA" : "DOCTOR", paId ?? assignment.DoctorId);

            try { await _db.SaveChangesAsync(); }
            catch (Exception ex)
            {
                return Ok(new { IsSuccess = false, Message = ex.InnerException?.Message ?? ex.Message });
            }

            return Ok(new { IsSuccess = true, Message = "Assignment marked as done. Pending handover to doctor." });
        }

        // GET /api/PAAssignment/active/{doctorId}
        // Returns all active (not completed, not cancelled, cash not confirmed) assignments for a doctor
        [HttpGet("active/{doctorId}")]
        public async Task<IActionResult> GetActiveForDoctor(long doctorId)
        {
            // Was restricted to AssignedAt falling on today — any open assignment made on a
            // prior day (e.g. still PendingHandover, waiting on the doctor) went invisible here
            // while still blocking a new one via Create's own unrestricted duplicate check
            // (same !IsCompleted && !IsCancelled, no date filter). That mismatch showed as
            // "Not assigned to a PA" on the child's vaccine page with Assign PA then failing —
            // confirmed live on 112 children. Now matches Create's own check exactly.
            // IsCashConfirmedByDoctor: once the doctor confirmed the cash the visit is settled, even when the row was
            // never closed (SQL clears, confirms before 2026-08-26). 20 such rows kept showing "With PA" (2027-01-01).
            var raw = await _db.PAAssignments
                .Where(a => a.DoctorId == doctorId
                         && !a.IsCompleted
                         && !a.IsCancelled
                         && !a.IsCashConfirmedByDoctor)
                .ToListAsync();

            var childIds = raw.Select(a => a.ChildId).Distinct().ToList();
            var paIds    = raw.Select(a => a.PersonalAssistantId).Distinct().ToList();

            var children = childIds.Any()
                ? await _db.Childs.Where(c => childIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id)
                : new Dictionary<long, VaccineAPI.Models.Child>();

            var pas = paIds.Any()
                ? await _db.PersonalAssistant.Where(p => paIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id)
                : new Dictionary<long, VaccineAPI.Models.PersonalAssistant>();

            // Schedule ids pinned to each assignment, so the child's vaccine page can colour
            // the date-group(s) that belong to it.
            var rawIds = raw.Select(a => a.Id).ToList();
            var links = rawIds.Any()
                ? await _db.PAAssignmentSchedules.Where(l => rawIds.Contains(l.AssignmentId))
                      .Select(l => new { l.AssignmentId, l.ScheduleId }).ToListAsync()
                : null;
            var linkLookup = links == null
                ? new Dictionary<long, List<long>>()
                : links.GroupBy(l => l.AssignmentId).ToDictionary(g => g.Key, g => g.Select(x => x.ScheduleId).ToList());

            var assignments = raw.Select(a => new {
                AssignmentId = a.Id,
                a.AssignedAt,
                a.Notes,
                // The child's vaccine page Reassign sheet starts from these (current date, visit window, area).
                a.TargetDate,
                a.IsScheduledVisit,
                WindowStart  = VaccineAPI.Services.VisitStatus.FormatHm(a.WindowStart),
                a.WindowMinutes,
                a.Area,
                a.BookingId,
                ScheduleIds  = linkLookup.ContainsKey(a.Id) ? linkLookup[a.Id] : new List<long>(),
                ChildId      = a.ChildId,
                ChildName    = children.ContainsKey(a.ChildId)             ? children[a.ChildId].Name       : "",
                Gender       = children.ContainsKey(a.ChildId)             ? children[a.ChildId].Gender     : "",
                DOB          = children.ContainsKey(a.ChildId)             ? children[a.ChildId].DOB        : (DateTime?)null,
                FatherName   = children.ContainsKey(a.ChildId)             ? children[a.ChildId].FatherName : "",
                PaId         = a.PersonalAssistantId,
                PaName       = pas.ContainsKey(a.PersonalAssistantId)      ? pas[a.PersonalAssistantId].Name : ""
            }).ToList();

            return Ok(new { IsSuccess = true, ResponseData = assignments });
        }

        // GET /api/PAAssignment/doctor/{doctorId}?clinicId=&paId=&status=&fromDate=&toDate=&requestingManagerId=
        // Doctor-facing tracking list — the gap GetByPA (PA-only, excludes completed) and
        // GetActiveForDoctor (today-only, unfiltered) both leave open. Scoped through the
        // doctor's own clinics (multi-clinic safe, same pattern as
        // PaCashHandoverController.GetReconciliation), with clinic/PA/status/date-range
        // filters all optional. status defaults to "Active" to match the doctor's usual
        // "what's outstanding" view; pass "All" for full history.
        //
        // requestingManagerId: set when a Manager (not the doctor) is calling this same
        // endpoint from the shared PA Assignment Tracking view. Requires ViewPaAssignmentStatus
        // and — unlike the doctor's own unrestricted view — further fences results down to only
        // clinics in that Manager's own ManagerAccess rows, so a Manager can never see
        // assignments at a clinic they don't personally have access to, even though the doctor
        // who owns all of them can.
        [HttpGet("doctor/{doctorId}")]
        public async Task<IActionResult> GetForDoctor(
            long doctorId,
            [FromQuery] long? clinicId = null,
            [FromQuery] long? paId = null,
            [FromQuery] string status = "Active",
            [FromQuery] DateTime? fromDate = null,
            [FromQuery] DateTime? toDate = null,
            [FromQuery] long? requestingManagerId = null)
        {
            var clinicIds = await _db.Clinics
                .Where(c => c.DoctorId == doctorId)
                .Select(c => c.Id)
                .ToListAsync();

            if (requestingManagerId.HasValue)
            {
                var managerPerm = await _db.ManagerPermissions.FirstOrDefaultAsync(p => p.ManagerId == requestingManagerId.Value);
                if (managerPerm == null || !managerPerm.ViewPaAssignmentStatus)
                    return Ok(new { IsSuccess = false, Message = "You do not have permission to view PA assignments." });

                var managerClinicIds = await _db.ManagerAccess
                    .Where(a => a.ManagerId == requestingManagerId.Value)
                    .Select(a => a.ClinicId)
                    .ToListAsync();
                clinicIds = clinicIds.Where(id => managerClinicIds.Contains(id)).ToList();
            }

            var query = _db.PAAssignments.Where(a =>
                a.DoctorId == doctorId &&
                (a.ClinicId == null ? !requestingManagerId.HasValue : clinicIds.Contains(a.ClinicId.Value)));

            if (clinicId.HasValue)
                query = query.Where(a => a.ClinicId == clinicId.Value);

            if (paId.HasValue)
                query = query.Where(a => a.PersonalAssistantId == paId.Value);

            if (fromDate.HasValue)
                query = query.Where(a => a.AssignedAt >= fromDate.Value.Date);

            if (toDate.HasValue)
                query = query.Where(a => a.AssignedAt < toDate.Value.Date.AddDays(1));

            switch (status)
            {
                case "Active":
                    // The PA cancel-request path (PendingCancellation) was removed 2026-11-26
                    // (PA_CANCEL_REDESIGN_SPEC.md §5); prod had no such rows.
                    query = query.Where(a => !a.IsCancelled && !a.IsCashConfirmedByDoctor
                                           && !a.IsCompleted && a.AssignmentStatus != "PendingHandover");
                    break;
                case "PendingHandover":
                    query = query.Where(a => !a.IsCancelled && !a.IsCashConfirmedByDoctor
                                           && !a.IsCompleted && a.AssignmentStatus == "PendingHandover");
                    break;
                case "CashConfirmed":
                    query = query.Where(a => a.IsCashConfirmedByDoctor);
                    break;
                case "Completed":
                    query = query.Where(a => a.IsCompleted);
                    break;
                case "Cancelled":
                    query = query.Where(a => a.IsCancelled);
                    break;
                case "All":
                default:
                    break;
            }

            var raw = await query.OrderByDescending(a => a.AssignedAt).ToListAsync();

            var childIds = raw.Select(a => a.ChildId).Distinct().ToList();
            var paIds    = raw.Select(a => a.PersonalAssistantId).Distinct().ToList();
            var clinicNameIds = raw.Where(a => a.ClinicId.HasValue).Select(a => a.ClinicId!.Value).Distinct().ToList();

            var children = childIds.Any()
                ? await _db.Childs.Where(c => childIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id)
                : new Dictionary<long, VaccineAPI.Models.Child>();

            var pas = paIds.Any()
                ? await _db.PersonalAssistant.Where(p => paIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id)
                : new Dictionary<long, VaccineAPI.Models.PersonalAssistant>();

            var clinicNames = clinicNameIds.Any()
                ? await _db.Clinics.Where(c => clinicNameIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name)
                : new Dictionary<long, string>();

            var assignmentIds = raw.Select(a => a.Id).ToList();
            var scheduleLinks = assignmentIds.Any()
                ? await _db.PAAssignmentSchedules.Where(l => assignmentIds.Contains(l.AssignmentId)).ToListAsync()
                : new List<PAAssignmentSchedule>();
            var scheduleIds = scheduleLinks.Select(l => l.ScheduleId).Distinct().ToList();
            var scheduleRows = scheduleIds.Any()
                ? await _db.Schedules.Where(s => scheduleIds.Contains(s.Id))
                    .Join(_db.Doses, s => s.DoseId, d => d.Id,
                        (s, d) => new DoseRow { ScheduleId = s.Id, DoseName = d.Name, Date = s.Date, IsDone = s.IsDone, GivenByPaId = s.GivenByPaId })
                    .ToListAsync()
                : new List<DoseRow>();
            var schedulesById = scheduleRows.ToDictionary(s => s.ScheduleId);

            var invoiceIds = raw.Where(a => a.InvoiceSubmissionId.HasValue).Select(a => a.InvoiceSubmissionId!.Value).Distinct().ToList();
            var invoiceAmounts = invoiceIds.Any()
                ? await _db.InvoiceSubmissions.Where(i => invoiceIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id, i => i.TotalAmount)
                : new Dictionary<long, decimal>();

            // Stage inputs (PA_TRACKING_MERGE_SPEC.md). Read separately and never serialised, because
            // amounts and payment flags must not reach a manager. The stage and its age are computed
            // here, in one place, so every screen shows the same answer.
            var factRows = scheduleIds.Any()
                ? await _db.Schedules.Where(s => scheduleIds.Contains(s.Id))
                    .Select(s => new { s.Id, s.IsDone, s.Amount, s.IsPaymentCollected, s.InvoiceSubmissionId, s.DoneAt })
                    .ToListAsync()
                : null;
            var factsById = factRows == null ? new Dictionary<long, VaccineAPI.Services.AssignmentStage.DoseFacts>()
                : factRows.ToDictionary(s => s.Id, s => new VaccineAPI.Services.AssignmentStage.DoseFacts
                {
                    IsDone = s.IsDone, Amount = s.Amount ?? 0m, IsPaymentCollected = s.IsPaymentCollected,
                    InvoiceSubmissionId = s.InvoiceSubmissionId, DoneAt = s.DoneAt
                });
            var factInvIds = factsById.Values.Where(f => f.InvoiceSubmissionId.HasValue).Select(f => f.InvoiceSubmissionId!.Value).Distinct().ToList();
            var invSubmittedAt = factInvIds.Any()
                ? await _db.InvoiceSubmissions.Where(i => factInvIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id, i => i.SubmittedAt)
                : new Dictionary<long, DateTime>();
            foreach (var f in factsById.Values)
                if (f.InvoiceSubmissionId.HasValue && invSubmittedAt.ContainsKey(f.InvoiceSubmissionId.Value))
                    f.InvoiceSubmittedAt = invSubmittedAt[f.InvoiceSubmissionId.Value];
            var nowUtc = DateTime.UtcNow;
            var forManager = requestingManagerId.HasValue;

            var result = raw.Select(a =>
            {
                var child = children.ContainsKey(a.ChildId) ? children[a.ChildId] : null;
                var pa    = pas.ContainsKey(a.PersonalAssistantId) ? pas[a.PersonalAssistantId] : null;

                var doses = scheduleLinks
                    .Where(l => l.AssignmentId == a.Id)
                    .Where(l => schedulesById.ContainsKey(l.ScheduleId))
                    .Select(l => schedulesById[l.ScheduleId])
                    .ToList();

                var stage = VaccineAPI.Services.AssignmentStage.Compute(a.AssignedAt, a.IsCashConfirmedByDoctor, a.CashConfirmedAt,
                    scheduleLinks.Where(l => l.AssignmentId == a.Id && factsById.ContainsKey(l.ScheduleId)).Select(l => factsById[l.ScheduleId]).ToList());
                // A manager only ever sees Assigned / Given: invoice, payment and cash steps are
                // collapsed server-side so the data never leaves the API.
                var stageNo = forManager && stage.Stage > 2 ? 2 : stage.Stage;
                var stageLabel = forManager && stage.Stage > 2 ? "Given" : stage.Label;

                return new
                {
                    Stage         = stageNo,
                    StageLabel    = stageLabel,
                    StageAgeDays  = VaccineAPI.Services.AssignmentStage.AgeDays(stage.Since, nowUtc),
                    AssignmentId  = a.Id,
                    a.AssignedAt,
                    a.TargetDate,
                    a.IsScheduledVisit,
                    WindowStart = VaccineAPI.Services.VisitStatus.FormatHm(a.WindowStart),
                    a.WindowMinutes,
                    a.Area,
                    a.BookingId,
                    a.VisitCompletedAt,
                    a.Notes,
                    a.AssignmentStatus,
                    a.IsCompleted,
                    a.IsCancelled,
                    a.IsAutoCreated,
                    a.CompletedAt,
                    a.CancelledAt,
                    a.CancelReason,
                    a.CancelledBy,
                    a.FollowUpClosedAt,
                    a.IsCashConfirmedByDoctor,
                    a.CashConfirmedAt,
                    ChildId    = a.ChildId,
                    ChildName  = child?.Name ?? "",
                    DOB        = child?.DOB ?? (DateTime?)null,
                    PaId       = a.PersonalAssistantId,
                    PaName     = pa?.Name ?? "",
                    ClinicId   = a.ClinicId,
                    ClinicName = a.ClinicId.HasValue && clinicNames.ContainsKey(a.ClinicId.Value) ? clinicNames[a.ClinicId.Value] : "",
                    DosesTotal = doses.Count,
                    DosesGiven = doses.Count(d => d.IsDone),
                    Doses      = doses,
                    // Never sent to a manager: managers get no cash or financial figure at all.
                    CashAmount = !forManager && a.InvoiceSubmissionId.HasValue && invoiceAmounts.ContainsKey(a.InvoiceSubmissionId.Value)
                        ? invoiceAmounts[a.InvoiceSubmissionId.Value] : (decimal?)null
                };
            }).ToList();

            return Ok(new { IsSuccess = true, ResponseData = result });
        }

        // GET /api/PAAssignment/pa-cancelled/{doctorId}?callerUserId=&securityStamp=
        // Visits a PA cancelled that nobody has picked up yet (PA_CANCEL_REDESIGN_SPEC.md §3.3), for the
        // doctor's Needs-you panel. Not date-filtered: a patient must not drop out because the cancel is old.
        // Picked up = every pinned dose is given, or another open assignment pins one of them; or the doctor
        // tapped "No visit needed" (FollowUpClosedAt). Doctor only (managers do not see the panel).
        [HttpGet("pa-cancelled/{doctorId}")]
        public async Task<IActionResult> GetPaCancelledPickups(long doctorId, [FromQuery] long? callerUserId = null, [FromQuery] string? securityStamp = null)
        {
            if (!(await VerifyDoctorCaller(doctorId, callerUserId, securityStamp)).Ok)
                return Ok(new { IsSuccess = false, Message = "Not authorised." });

            var cands = await _db.PAAssignments
                .Where(a => a.DoctorId == doctorId && a.IsCancelled && a.CancelledBy == "PA" && a.FollowUpClosedAt == null)
                .ToListAsync();
            if (cands.Count == 0) return Ok(new { IsSuccess = true, ResponseData = new List<object>() });

            var candIds = cands.Select(a => a.Id).ToList();
            var links = await _db.PAAssignmentSchedules.Where(l => candIds.Contains(l.AssignmentId)).ToListAsync();
            var sIds = links.Select(l => l.ScheduleId).Distinct().ToList();
            var doseRows = sIds.Any()
                ? await _db.Schedules.Where(s => sIds.Contains(s.Id))
                    .Join(_db.Doses, s => s.DoseId, d => d.Id, (s, d) => new { s.Id, s.IsDone, d.Name })
                    .ToListAsync()
                : new();
            var doseById = doseRows.ToDictionary(x => x.Id);
            // Doses pinned by any open assignment: those are picked up again.
            var openPinned = sIds.Any()
                ? (await _db.PAAssignmentSchedules.Where(l => sIds.Contains(l.ScheduleId))
                    .Join(_db.PAAssignments, l => l.AssignmentId, a => a.Id, (l, a) => new { l.ScheduleId, a.Id, a.IsCancelled, a.IsCashConfirmedByDoctor })
                    .Where(x => !x.IsCancelled && !x.IsCashConfirmedByDoctor)
                    .Select(x => x.ScheduleId).ToListAsync()).ToHashSet()
                : new HashSet<long>();

            var kidIds = cands.Select(a => a.ChildId).Distinct().ToList();
            var kids = await _db.Childs.Where(c => kidIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name ?? "");
            var paIdsC = cands.Select(a => a.PersonalAssistantId).Distinct().ToList();
            var paNames = await _db.PersonalAssistant.Where(p => paIdsC.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Name ?? "");

            var rows = cands.Select(a =>
            {
                var mine = links.Where(l => l.AssignmentId == a.Id && doseById.ContainsKey(l.ScheduleId)).Select(l => doseById[l.ScheduleId]).ToList();
                var needs = mine.Any(d => !d.IsDone) && !mine.Any(d => openPinned.Contains(d.Id));
                return new
                {
                    NeedsPickup = needs,
                    AssignmentId = a.Id,
                    a.ChildId,
                    ChildName = kids.ContainsKey(a.ChildId) ? kids[a.ChildId] : "",
                    PaId = a.PersonalAssistantId,
                    PaName = paNames.ContainsKey(a.PersonalAssistantId) ? paNames[a.PersonalAssistantId] : "",
                    a.CancelledAt,
                    a.CancelReason,
                    Doses = mine.Where(d => !d.IsDone).Select(d => d.Name).ToList()
                };
            })
            .Where(r => r.NeedsPickup)
            .OrderByDescending(r => r.CancelledAt)
            .ToList();

            return Ok(new { IsSuccess = true, ResponseData = rows });
        }

        // ───────────── PA Daily Route (spec v3.1) ─────────────

        // Doctor-side caller check shared by the route writes: verified session, owns the doctor.
        private async Task<(bool Ok, Doctor? Doctor)> VerifyDoctorCaller(long doctorId, long? userId, string? stamp)
        {
            var doctor = await _db.Doctors.FirstOrDefaultAsync(d => d.Id == doctorId);
            if (doctor == null || !await VerifyCaller(userId, stamp) || userId!.Value != doctor.UserId) return (false, null);
            return (true, doctor);
        }

        // GET /api/PAAssignment/route/{doctorId}?date=yyyy-MM-dd — the day's scheduled visits, ranked and
        // with derived state. Batched like GetForDoctor (no per-row queries). Managers: read-only, fenced
        // to their clinics, completion is a boolean (no payment detail).
        [HttpGet("route/{doctorId}")]
        public async Task<IActionResult> GetRoute(long doctorId, [FromQuery] DateTime? date = null,
            [FromQuery] long? requestingManagerId = null, [FromQuery] long? callerUserId = null, [FromQuery] string? securityStamp = null)
        {
            var forManager = requestingManagerId.HasValue;
            List<long>? managerClinics = null;
            if (forManager)
            {
                var perm = await _db.ManagerPermissions.FirstOrDefaultAsync(p => p.ManagerId == requestingManagerId!.Value);
                if (perm == null || !perm.ViewPaAssignmentStatus)
                    return Ok(new { IsSuccess = false, Message = "You do not have permission to view PA assignments." });
                managerClinics = await _db.ManagerAccess.Where(a => a.ManagerId == requestingManagerId!.Value).Select(a => a.ClinicId).ToListAsync();
            }
            else if (!(await VerifyDoctorCaller(doctorId, callerUserId, securityStamp)).Ok)
                return Ok(new { IsSuccess = false, Message = "Not authorised." });

            var now = Pkt.NowWall();
            var day = (date ?? now).Date;
            var dayEnd = day.AddDays(1);

            var raw = await _db.PAAssignments
                .Where(a => a.DoctorId == doctorId && !a.IsCancelled && !a.IsAutoCreated
                            && a.TargetDate >= day && a.TargetDate < dayEnd)
                .ToListAsync();
            if (forManager) raw = raw.Where(a => a.ClinicId.HasValue && managerClinics!.Contains(a.ClinicId.Value)).ToList();

            var atClinic = raw.Count(a => !a.IsScheduledVisit);
            var visits = raw.Where(a => a.IsScheduledVisit).ToList();
            var ids = visits.Select(a => a.Id).ToList();
            var childIds = visits.Select(a => a.ChildId).Distinct().ToList();
            var paIds = visits.Select(a => a.PersonalAssistantId).Distinct().ToList();

            var children = childIds.Any() ? await _db.Childs.Where(c => childIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id) : new Dictionary<long, Child>();
            var pas = paIds.Any() ? await _db.PersonalAssistant.Where(p => paIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id) : new Dictionary<long, PersonalAssistant>();
            var links = ids.Any() ? await _db.PAAssignmentSchedules.Where(l => ids.Contains(l.AssignmentId)).ToListAsync() : new List<PAAssignmentSchedule>();
            var schedIds = links.Select(l => l.ScheduleId).Distinct().ToList();
            var facts = schedIds.Any()
                ? (await _db.Schedules.Where(s => schedIds.Contains(s.Id))
                    .Select(s => new { s.Id, s.DoseId, s.IsDone, s.Amount, s.IsPaymentCollected, s.GivenDate }).ToListAsync()).ToDictionary(s => s.Id)
                : null;
            var doseIds = facts == null ? new List<long>() : facts.Values.Select(f => f.DoseId).Distinct().ToList();
            var doseNames = doseIds.Any() ? await _db.Doses.Where(d => doseIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Name) : new Dictionary<long, string>();

            // Visit counts for the day strip: scheduled visits per day, today for 22 days (same doctor/clinic fence).
            var stripFrom = now.Date;
            var stripRaw = await _db.PAAssignments
                .Where(a => a.DoctorId == doctorId && !a.IsCancelled && !a.IsAutoCreated && a.IsScheduledVisit
                            && a.TargetDate >= stripFrom && a.TargetDate < stripFrom.AddDays(22))
                .Select(a => new { a.TargetDate, a.ClinicId }).ToListAsync();
            if (forManager) stripRaw = stripRaw.Where(a => a.ClinicId.HasValue && managerClinics!.Contains(a.ClinicId.Value)).ToList();
            var dayCounts = stripRaw.GroupBy(a => a.TargetDate!.Value.Date).ToDictionary(g => g.Key.ToString("yyyy-MM-dd"), g => g.Count());
            var pending = new HashSet<long>(ids.Any()
                ? await _db.VaccineRefusals.Where(r => r.Status == "Pending" && ids.Contains(r.AssignmentId)).Select(r => r.AssignmentId).ToListAsync()
                : new List<long>());

            VaccineAPI.Services.VisitStatus.Stop ToStop(PAAssignment a, bool hidePayment)
            {
                var doseFacts = links.Where(l => l.AssignmentId == a.Id && facts != null && facts.ContainsKey(l.ScheduleId))
                    .Select(l => facts![l.ScheduleId]).ToList();
                return new VaccineAPI.Services.VisitStatus.Stop
                {
                    Id = a.Id, PersonalAssistantId = a.PersonalAssistantId, TargetDate = a.TargetDate, WindowStart = a.WindowStart,
                    WindowMinutes = a.WindowMinutes, VisitOrder = a.VisitOrder, AssignedAt = a.AssignedAt,
                    VisitCompletedAt = a.VisitCompletedAt, RefusalPending = pending.Contains(a.Id),
                    Doses = hidePayment ? new List<(decimal, bool)>() : doseFacts.Select(f => ((f.Amount ?? 0m), f.IsPaymentCollected)).ToList(),
                    PaymentHidden = hidePayment
                };
            }

            var minute = (int)now.TimeOfDay.TotalMinutes;
            // Managers get a boolean: no payment detail, so completion is just the PA's tap.
            var computed = VaccineAPI.Services.VisitStatus.Compute(visits.Select(a => ToStop(a, forManager)), now.Date, minute)
                .ToDictionary(r => r.Id);

            var stops = visits.Select(a =>
            {
                var r = computed[a.Id];
                var child = children.ContainsKey(a.ChildId) ? children[a.ChildId] : null;
                var given = links.Where(l => l.AssignmentId == a.Id && facts != null && facts.ContainsKey(l.ScheduleId))
                    .Select(l => facts![l.ScheduleId]).Where(f => f.IsDone && f.GivenDate.HasValue).Select(f => f.GivenDate!.Value).ToList();
                return new
                {
                    AssignmentId = a.Id,
                    PaId = a.PersonalAssistantId,
                    PaName = pas.ContainsKey(a.PersonalAssistantId) ? pas[a.PersonalAssistantId].Name : "",
                    ChildId = a.ChildId,
                    ChildName = child?.Name ?? "",
                    Area = a.Area,
                    WindowStart = VaccineAPI.Services.VisitStatus.FormatHm(a.WindowStart),
                    WindowMinutes = (int)a.WindowMinutes,
                    WindowEnd = a.WindowStart.HasValue ? VaccineAPI.Services.VisitStatus.FormatHm(a.WindowStart.Value.Add(TimeSpan.FromMinutes(a.WindowMinutes))) : null,
                    r.StopNumber,
                    r.State,
                    r.NeedsTime,
                    CompletedAt = r.CompletedAt.HasValue ? Pkt.Iso(r.CompletedAt.Value) : null,
                    RefusalPending = pending.Contains(a.Id),
                    ExplicitCompletion = !forManager && a.VisitCompletedAt.HasValue,
                    DoseCount = links.Count(l => l.AssignmentId == a.Id),
                    Doses = links.Where(l => l.AssignmentId == a.Id && facts != null && facts.ContainsKey(l.ScheduleId))
                        .Select(l => facts![l.ScheduleId]).Select(f => new { Name = doseNames.ContainsKey(f.DoseId) ? doseNames[f.DoseId] : "", Given = f.IsDone }).ToList(),
                    PapersDate = given.Any() ? given.Max() : (DateTime?)null,
                    CashConfirmed = a.IsCashConfirmedByDoctor
                };
            }).OrderBy(s => s.PaName).ThenBy(s => s.StopNumber).ToList();

            return Ok(new
            {
                IsSuccess = true,
                ResponseData = new
                {
                    Date = day.ToString("yyyy-MM-dd"),
                    PktNow = now.ToString("HH:mm"),
                    PktToday = now.ToString("yyyy-MM-dd"),
                    AtClinicCount = atClinic,
                    DayCounts = dayCounts,
                    Stops = stops
                }
            });
        }

        public class VisitEditDto
        {
            public long DoctorId { get; set; }
            public DateTime? TargetDate { get; set; }
            public string? WindowStart { get; set; }
            public int? WindowMinutes { get; set; }
            public string? Area { get; set; }
            public long? CallerUserId { get; set; }
            public string? SecurityStamp { get; set; }
        }

        public class VisitActionDto
        {
            public long DoctorId { get; set; }
            public string? Direction { get; set; }
            public bool Confirm { get; set; }
            public long? CallerUserId { get; set; }
            public string? SecurityStamp { get; set; }
        }

        // Tells the PA (and, for a scheduled home visit, the parent) that the visit's date, time or area changed.
        // The caller saves. Skipped when the visit is not open or nothing the PA would see actually changed.
        private async Task NotifyVisitChanged(PAAssignment a, string before, string after, bool timeCleared = false)
        {
            if (before.Trim() == after.Trim()) return;
            var kid = await _db.Childs.FindAsync(a.ChildId);
            var name = kid?.Name ?? "A patient";
            VaccineAPI.Services.NotifyHelper.Add(_db, "PaVisitChanged", "PA", a.PersonalAssistantId, "Visit changed",
                $"{name}: visit changed from {before.Trim()} to {after.Trim()}." + (timeCleared ? " A new time is needed." : ""),
                a.ChildId, a.ClinicId);
            if (a.IsScheduledVisit && kid != null)
                VaccineAPI.Services.NotifyHelper.Add(_db, "VisitChanged", "PARENT", kid.UserId, "Home visit updated",
                    a.TargetDate.HasValue ? $"{name}'s home visit is now on {VisitWhen(a)}." : $"{name}'s home visit is now {after.Trim()}.", a.ChildId, a.ClinicId);
        }

        // "30 Dec 15:00 DHA", as EditVisit writes it. A visit without a date reads "no date".
        private static string VisitText(PAAssignment a) =>
            ((a.TargetDate.HasValue ? $"{a.TargetDate:dd MMM}" : "no date")
             + (a.IsScheduledVisit ? $" {VaccineAPI.Services.VisitStatus.FormatHm(a.WindowStart) ?? "TBD"} {a.Area}" : "")).Trim();

        // For the parent: "Tue 30 Dec, 3:00 pm", or the day alone while no time is set.
        private static string VisitWhen(PAAssignment a) =>
            VaccineAPI.Services.VisitFollowThrough.DayText(a.TargetDate!.Value)
            + (a.WindowStart.HasValue
                ? ", " + a.TargetDate.Value.Date.Add(a.WindowStart.Value).ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture).ToLowerInvariant()
                : "");

        private static bool VisitOpen(PAAssignment a) => a.IsScheduledVisit && !a.IsCancelled && !a.IsCashConfirmedByDoctor;

        // PATCH {id}/visit — doctor edits date / window / area as entered (R2, R3).
        [HttpPatch("{id}/visit")]
        public async Task<IActionResult> EditVisit(long id, [FromBody] VisitEditDto dto)
        {
            var a = await _db.PAAssignments.FindAsync(id);
            if (a == null || a.DoctorId != dto.DoctorId) return Ok(new { IsSuccess = false, Message = "Assignment not found" });
            if (!(await VerifyDoctorCaller(dto.DoctorId, dto.CallerUserId, dto.SecurityStamp)).Ok)
                return Ok(new { IsSuccess = false, Message = "Not authorised." });
            if (!VisitOpen(a)) return Ok(new { IsSuccess = false, Message = "This is not an open scheduled visit." });

            var dateMoved = dto.TargetDate?.Date != a.TargetDate?.Date;
            var err = VaccineAPI.Services.VisitStatus.Validate(true, dto.TargetDate, dto.WindowStart, dto.WindowMinutes, dto.Area,
                dateMoved && dto.TargetDate.HasValue && dto.TargetDate.Value.Date < Pkt.Today().Date, Pkt.Today(), out var ws, out var wm, out var area);
            if (err != null) return Ok(new { IsSuccess = false, Message = err });

            var before = $"{a.TargetDate:dd MMM} {VaccineAPI.Services.VisitStatus.FormatHm(a.WindowStart) ?? "TBD"} {a.Area}";
            var oldWm = a.WindowMinutes;
            if (dateMoved || ws != a.WindowStart)
                await VaccineAPI.Services.VisitFollowThrough.CloseRefusals(_db, a, VaccineAPI.Services.VisitFollowThrough.RefusalMoved,
                    "DOCTOR", a.DoctorId, "Refusal report closed: the visit moved to another day or time");
            a.TargetDate = dto.TargetDate?.Date;
            a.WindowStart = ws;
            a.WindowMinutes = (short)wm;
            a.Area = area;
            if (dateMoved || ws == null) a.VisitOrder = null;
            VaccineAPI.Services.AssignmentAudit.Add(_db, "VisitEdited", a, "DOCTOR", a.DoctorId,
                $"Visit changed from {before.Trim()} to {a.TargetDate:dd MMM} {VaccineAPI.Services.VisitStatus.FormatHm(a.WindowStart) ?? "TBD"} {a.Area}".Trim());
            var afterText = $"{a.TargetDate:dd MMM} {VaccineAPI.Services.VisitStatus.FormatHm(a.WindowStart) ?? "TBD"} {a.Area}";
            // A window-length-only edit changes nothing the PA reads in the text, so it is not announced.
            await NotifyVisitChanged(a, before, afterText);
            try { await _db.SaveChangesAsync(); }
            catch (Exception ex) { return Ok(new { IsSuccess = false, Message = ex.InnerException?.Message ?? ex.Message }); }
            return Ok(new { IsSuccess = true });
        }

        // PATCH {id}/visit-order — doctor moves a stop up or down within its PA's day (R1, R2).
        [HttpPatch("{id}/visit-order")]
        public async Task<IActionResult> MoveVisit(long id, [FromBody] VisitActionDto dto)
        {
            var a = await _db.PAAssignments.FindAsync(id);
            if (a == null || a.DoctorId != dto.DoctorId) return Ok(new { IsSuccess = false, Message = "Assignment not found" });
            if (!(await VerifyDoctorCaller(dto.DoctorId, dto.CallerUserId, dto.SecurityStamp)).Ok)
                return Ok(new { IsSuccess = false, Message = "Not authorised." });
            if (!VisitOpen(a) || !a.TargetDate.HasValue) return Ok(new { IsSuccess = false, Message = "This is not an open scheduled visit with a date." });
            var up = dto.Direction == "up";
            if (!up && dto.Direction != "down") return Ok(new { IsSuccess = false, Message = "Direction must be up or down." });

            var day = a.TargetDate.Value.Date;
            var peers = (await _db.PAAssignments
                .Where(x => x.DoctorId == a.DoctorId && x.PersonalAssistantId == a.PersonalAssistantId && x.IsScheduledVisit
                            && !x.IsCancelled && !x.IsCashConfirmedByDoctor && x.TargetDate >= day && x.TargetDate < day.AddDays(1))
                .ToListAsync())
                .Select(x => new { A = x, S = new VaccineAPI.Services.VisitStatus.Stop { Id = x.Id, WindowStart = x.WindowStart, VisitOrder = x.VisitOrder } })
                .OrderBy(x => x.S, VaccineAPI.Services.VisitStatus.Order).ToList();
            var idx = peers.FindIndex(x => x.A.Id == a.Id);
            var ni = up ? idx - 1 : idx + 1;
            if (idx < 0 || ni < 0 || ni >= peers.Count) return Ok(new { IsSuccess = true, NoChange = true });
            var nb = peers[ni].A;

            if (a.WindowStart != nb.WindowStart)
            {
                if (!a.WindowStart.HasValue)
                    return Ok(new { IsSuccess = false, NeedsTime = true, Message = "Set a time for this stop first. Stops without a time always come last." });
                if (!nb.WindowStart.HasValue)
                    return Ok(new { IsSuccess = false, Message = "Stops without a time always come last. Remove the time on this stop to place it there." });
                if (!dto.Confirm)
                    return Ok(new { IsSuccess = false, NeedsConfirm = true, AdoptWindowStart = VaccineAPI.Services.VisitStatus.FormatHm(nb.WindowStart),
                                    Message = "Moving past this stop changes the time to " + VaccineAPI.Services.VisitStatus.FormatHm(nb.WindowStart) + "." });
                a.WindowStart = nb.WindowStart;
            }

            // Renumber the same-time group so the moved stop sits just before (up) or after (down) the neighbour.
            var group = peers.Select(x => x.A).Where(x => x.WindowStart == nb.WindowStart && x.Id != a.Id).ToList();
            var at = group.FindIndex(x => x.Id == nb.Id);
            group.Insert(up ? at : at + 1, a);
            for (var i = 0; i < group.Count; i++) group[i].VisitOrder = i + 1;
            VaccineAPI.Services.AssignmentAudit.Add(_db, "VisitReordered", a, "DOCTOR", a.DoctorId, "Stop moved " + (up ? "earlier" : "later"));
            try { await _db.SaveChangesAsync(); }
            catch (Exception ex) { return Ok(new { IsSuccess = false, Message = ex.InnerException?.Message ?? ex.Message }); }
            return Ok(new { IsSuccess = true });
        }

        // PATCH {id}/visit-complete — "Visit completed" (spec 4, v3.2). Needs every billable pinned dose paid. The
        // assigned PA (today or earlier) or the doctor on the PA's behalf.
        [HttpPatch("{id}/visit-complete")]
        public async Task<IActionResult> CompleteVisit(long id, [FromBody] VisitActionDto dto)
        {
            var a = await _db.PAAssignments.FindAsync(id);
            if (a == null) return Ok(new { IsSuccess = false, Message = "Assignment not found" });
            if (!await VerifyCaller(dto.CallerUserId, dto.SecurityStamp)) return Ok(new { IsSuccess = false, Message = "Not authorised." });

            string actorType; long actorId;
            var doctor = await _db.Doctors.FirstOrDefaultAsync(d => d.Id == a.DoctorId);
            var pa = await _db.PersonalAssistant.FirstOrDefaultAsync(p => p.Id == a.PersonalAssistantId);
            if (doctor != null && dto.CallerUserId == doctor.UserId) { actorType = "DOCTOR"; actorId = a.DoctorId; }
            else if (pa != null && dto.CallerUserId == pa.UserId)
            {
                actorType = "PA"; actorId = pa.Id;
                if (a.TargetDate.HasValue && a.TargetDate.Value.Date > Pkt.Today().Date)
                    return Ok(new { IsSuccess = false, Message = "A visit cannot be completed before its date." });
            }
            else return Ok(new { IsSuccess = false, Message = "Not authorised." });

            if (!VisitOpen(a)) return Ok(new { IsSuccess = false, Message = "This is not an open scheduled visit." });
            if (a.VisitCompletedAt.HasValue) return Ok(new { IsSuccess = true, AlreadyCompleted = true });

            var pinned = await (from l in _db.PAAssignmentSchedules join s in _db.Schedules on l.ScheduleId equals s.Id
                                where l.AssignmentId == a.Id
                                select new { s.Amount, s.IsPaymentCollected }).ToListAsync();
            var billable = pinned.Where(p => (p.Amount ?? 0m) > 0).ToList();
            if (billable.Count == 0 || billable.Any(p => !p.IsPaymentCollected))
                return Ok(new { IsSuccess = false, Message = "Record the payment mode before completing the visit." });

            a.VisitCompletedAt = DateTime.UtcNow;
            // Payment is Mark Done (v3.2): completing the visit also hands the cash over to the doctor.
            if (a.AssignmentStatus != "PendingHandover" && !a.IsCompleted)
                await ApplyPendingHandover(a, actorType, actorId);
            VaccineAPI.Services.AssignmentAudit.Add(_db, "VisitCompleted", a, actorType, actorId,
                actorType == "DOCTOR" ? "Visit marked completed by the doctor" : "Visit marked completed by the PA");
            try { await _db.SaveChangesAsync(); }
            catch (Exception ex) { return Ok(new { IsSuccess = false, Message = ex.InnerException?.Message ?? ex.Message }); }
            return Ok(new { IsSuccess = true });
        }

        // PATCH {id}/visit-reopen — doctor reopens a completed visit.
        [HttpPatch("{id}/visit-reopen")]
        public async Task<IActionResult> ReopenVisit(long id, [FromBody] VisitActionDto dto)
        {
            var a = await _db.PAAssignments.FindAsync(id);
            if (a == null || a.DoctorId != dto.DoctorId) return Ok(new { IsSuccess = false, Message = "Assignment not found" });
            if (!(await VerifyDoctorCaller(dto.DoctorId, dto.CallerUserId, dto.SecurityStamp)).Ok)
                return Ok(new { IsSuccess = false, Message = "Not authorised." });
            if (!a.VisitCompletedAt.HasValue) return Ok(new { IsSuccess = false, Message = "This visit is not completed." });
            a.VisitCompletedAt = null;
            VaccineAPI.Services.AssignmentAudit.Add(_db, "VisitReopened", a, "DOCTOR", a.DoctorId, "Visit completion reopened");
            try { await _db.SaveChangesAsync(); }
            catch (Exception ex) { return Ok(new { IsSuccess = false, Message = ex.InnerException?.Message ?? ex.Message }); }
            return Ok(new { IsSuccess = true });
        }
    }

    public class ApproveRecordDto
    {
        public long? CallerUserId { get; set; }
        public string? SecurityStamp { get; set; }
    }

    public class CancelAssignmentDto
    {
        public string CallerType { get; set; } // "DOCTOR" or "PA"
        public long CallerId { get; set; }
        public string? Reason { get; set; }
        // PA cancel only: CANT_REACH | NOT_AVAILABLE | OTHER (Reason is the note; required for OTHER).
        public string? ReasonCode { get; set; }
        public long? CallerUserId { get; set; }
        public string? SecurityStamp { get; set; }
    }

    public class PaMoveDto
    {
        public DateTime NewDate { get; set; }
        public long? CallerUserId { get; set; }
        public string? SecurityStamp { get; set; }
    }

    public class ReassignDto
    {
        public long NewPaId { get; set; }
        public string? Notes { get; set; }
        // Why the doctor reassigned (written to the assignment history). Optional, additive.
        public string? Reason { get; set; }
        public DateTime? TargetDate { get; set; }
        // Optional visit edit. Null IsScheduledVisit = carry the old visit fields unchanged.
        public bool? IsScheduledVisit { get; set; }
        public string? WindowStart { get; set; }   // "HH:mm" PKT wall time
        public int? WindowMinutes { get; set; }
        public string? Area { get; set; }
        // The home booking this visit is for, when the old assignment had none (Bookings page, "Already with X").
        // It is linked and, if still pending, confirmed.
        public long? BookingId { get; set; }
        public string? BookingDoctorComment { get; set; }
        public long? RequestingManagerId { get; set; }
        // Required on the doctor-initiated path (RequestingManagerId absent) — ignored when a
        // manager is calling, since that path is fenced by ManagerPermission/ManagerAccess instead.
        public long? CallerUserId { get; set; }
        public string? SecurityStamp { get; set; }
    }

    public class TakeBackDto
    {
        public string? Reason { get; set; }
        public long? CallerUserId { get; set; }
        public string? SecurityStamp { get; set; }
    }

    public class SetTargetDateDto
    {
        public long DoctorId { get; set; }
        public DateTime? TargetDate { get; set; }
    }

    public class RejectCancelDto
    {
        public long DoctorId { get; set; }
        public string? Notes { get; set; }
    }

    public class CreateAssignmentDto
    {
        public long DoctorId { get; set; }
        public long? ClinicId { get; set; }
        public long PersonalAssistantId { get; set; }
        public long ChildId { get; set; }
        public string? Notes { get; set; }
        public List<long> ScheduleIds { get; set; } = new List<long>();
        // Given + undone ids of the clicked date-group. Lets the orphan-invoice test recognise a
        // dose from the clicked group even when the group is already fully given (ScheduleIds is
        // undone-only, so it is empty then). Optional: older clients omit it.
        public List<long> GroupScheduleIds { get; set; } = new List<long>();
        public DateTime? TargetDate { get; set; }
        // PA Daily Route (spec v3.1). All optional; older clients omit them.
        public bool? IsScheduledVisit { get; set; }
        public string? WindowStart { get; set; }   // "HH:mm" PKT wall time
        public int? WindowMinutes { get; set; }
        public string? Area { get; set; }
        public long? BookingId { get; set; }
        // True = the doctor said this visit is not for the child's pending home booking. Leave both out and the
        // server links the nearest pending one (screens older than PA_ASSIGN_FIXES_SPEC.md).
        public bool? NoBooking { get; set; }
        // Doctor's note saved on the booking when this assignment confirms it.
        public string? BookingDoctorComment { get; set; }
        public long? RequestingManagerId { get; set; }
        // Required on the doctor-initiated path (RequestingManagerId absent) — ignored when a
        // manager is calling, since that path is fenced by ManagerPermission/ManagerAccess instead.
        public long? CallerUserId { get; set; }
        public string? SecurityStamp { get; set; }
    }

    public class DoseRow
    {
        public long ScheduleId { get; set; }
        public string DoseName { get; set; } = "";
        public DateTime Date { get; set; }
        public bool IsDone { get; set; }
        public long? GivenByPaId { get; set; }
    }
}
