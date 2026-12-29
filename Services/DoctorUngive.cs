using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using VaccineAPI.Models;

namespace VaccineAPI.Services
{
    // UNGIVE_GUARDS_SPEC.md section 4 (owner, 2026-12-28): a doctor ungive is never blocked by an invoice, and the
    // invoice is never deleted. Other given doses remain on it: the total drops by this dose's amount and a confirmed
    // invoice stays confirmed. It was the last given dose: the invoice is Cancelled and kept. Every case leaves a record.
    public static class DoctorUngive
    {
        public const string LogCode = "DoctorUngiveInvoice";

        // One ungive at a time per child. The total is read, reduced and saved: without this a double tap, or two doses
        // of one invoice ungiven together, could reduce it twice or lose one reduction. The API is a single process.
        private static readonly object[] Locks = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();
        public static object LockFor(long childId) => Locks[(int)(Math.Abs(childId) % Locks.Length)];

        // Call while dose.InvoiceSubmissionId is still set. doseAmount: the dose's own amount before the ungive clears it.
        // The caller clears the dose and saves.
        public static void ApplyToInvoice(Context db, Schedule dose, decimal? doseAmount)
        {
            if (!dose.InvoiceSubmissionId.HasValue) return;
            var inv = db.InvoiceSubmissions.FirstOrDefault(i => i.Id == dose.InvoiceSubmissionId.Value);
            if (inv == null || inv.InvoiceStatus == "Cancelled") return;   // the link is a leftover: no money behind it

            // Filtered again in memory: doses ungiven earlier in the same bulk request are changed but not saved yet.
            var onInvoice = db.Schedules.Where(s => s.InvoiceSubmissionId == inv.Id && s.Id != dose.Id).ToList()
                .Where(s => s.InvoiceSubmissionId == inv.Id).ToList();
            var stillGiven = onInvoice.Where(s => s.IsDone).ToList();
            var undecided = UngiveReversalGuard.PendingUngiveLogIdsForInvoice(db, inv.Id, inv.ChildId).Count > 0;

            var oldTotal = inv.TotalAmount;
            var amount = Math.Max(0m, doseAmount ?? 0m);
            var cancelled = stillGiven.Count == 0 && !undecided;

            SettleRequestsFor(db, dose, inv.Id);
            if (cancelled) Cancel(db, inv, onInvoice);
            else Reduce(db, inv, dose, amount, stillGiven);

            Record(db, inv, dose, doseAmount, oldTotal, cancelled);
        }

        // The PA ungave this dose, gave it again, and the first request is still open. This ungive takes the dose off the
        // invoice, so approving that request afterwards would take the same money off a second time.
        private static void SettleRequestsFor(Context db, Schedule dose, long invoiceId)
        {
            var needle = "ScheduleId: " + dose.Id + " |";
            foreach (var l in UngiveReversalGuard.Pending(db).Where(l => l.PatientId == dose.ChildId && l.Notes.Contains(needle)).ToList())
            {
                var p = UngiveReversalGuard.ParseNotes(l.Notes);
                if (p.ScheduleId != dose.Id || p.InvoiceId != invoiceId) continue;
                l.IsReversalApproved = true;
                l.Notes += " | Settled: the doctor ungave this dose";
            }
        }

        private static void Cancel(Context db, InvoiceSubmission inv, List<Schedule> notGivenOnInvoice)
        {
            // The amount, the Confirm and the bank amount stay on the row: they are the record of what was settled.
            inv.InvoiceStatus = "Cancelled";
            inv.HasPendingAmendment = false;
            inv.PendingHandover = false;
            foreach (var am in PendingAmendments(db, inv.Id))
            {
                am.IsRejectedByDoctor = true;
                am.RejectedAt = DateTime.UtcNow;
            }
            foreach (var a in db.PAAssignments.Where(a => a.InvoiceSubmissionId == inv.Id).ToList())
                a.InvoiceSubmissionId = null;
            foreach (var s in notGivenOnInvoice) s.InvoiceSubmissionId = null;
        }

        private static void Reduce(Context db, InvoiceSubmission inv, Schedule dose, decimal amount, List<Schedule> stillGiven)
        {
            var oldTotal = inv.TotalAmount;
            // Never below the visit fee: an old total that does not match its doses must not go negative.
            inv.TotalAmount = Math.Max(Math.Min(oldTotal, inv.ConsultationFee), oldTotal - amount);

            foreach (var am in PendingAmendments(db, inv.Id).Where(x => x.AmendmentType == "Edit"))
            {
                am.OldAmount = inv.TotalAmount;
                am.NewAmount = Math.Max(0m, am.NewAmount - amount);
            }

            if (inv.TotalAmount != oldTotal)
            {
                var now = DateTime.UtcNow;
                db.InvoiceAmendments.Add(new InvoiceAmendment
                {
                    InvoiceSubmissionId = inv.Id, AmendmentType = "Edit", OldAmount = oldTotal, NewAmount = inv.TotalAmount,
                    NewConsultationFee = inv.ConsultationFee, DoctorId = inv.DoctorId, CreatedAt = now,
                    IsApprovedByDoctor = true, ApprovedAt = now, ApprovedByDoctorId = inv.DoctorId,
                    Notes = $"Doctor ungave {DoseName(db, dose)}"
                });
            }

            // An open visit whose given doses are all gone from this invoice must not keep pointing at it: the other
            // visit's doses hold it now, and the leftover link would keep the emptied visit open for ever.
            if (stillGiven.Count == 0) return;
            var givenIds = stillGiven.Select(s => s.Id).ToList();
            foreach (var a in db.PAAssignments.Where(a => a.InvoiceSubmissionId == inv.Id && !a.IsCashConfirmedByDoctor).ToList())
            {
                var pins = db.PAAssignmentSchedules.Where(l => l.AssignmentId == a.Id).Select(l => l.ScheduleId).ToList();
                if (pins.Contains(dose.Id) && !pins.Any(p => givenIds.Contains(p))) a.InvoiceSubmissionId = null;
            }
        }

        private static void Record(Context db, InvoiceSubmission inv, Schedule dose, decimal? doseAmount, decimal oldTotal, bool cancelled)
        {
            var me = AuthContext.Current;
            var name = DoseName(db, dose);
            var what = cancelled
                ? $"Invoice {inv.Id} of Rs. {oldTotal:N0} cancelled"
                : inv.TotalAmount != oldTotal
                    ? $"Invoice {inv.Id} changed from Rs. {oldTotal:N0} to Rs. {inv.TotalAmount:N0}"
                    : $"Invoice {inv.Id} stays at Rs. {oldTotal:N0}";
            var detail = new
            {
                invoiceId = inv.Id, scheduleId = dose.Id, doseAmount, amountKnown = doseAmount.HasValue, oldTotal,
                newTotal = cancelled ? 0m : inv.TotalAmount, cancelled, wasConfirmed = inv.IsConfirmedByDoctor,
                paId = inv.PaId, byUserId = me?.UserId, byRole = me?.Role
            };
            // An old invoice can name a PA who was deleted since. The log row points at the PA table, so a missing PA would
            // make the save fail and block the ungive.
            var paId = inv.PaId.HasValue && db.PersonalAssistant.Any(p => p.Id == inv.PaId.Value) ? inv.PaId : null;
            db.PaActivityLogs.Add(new PaActivityLog
            {
                PaId = paId, DoctorId = inv.DoctorId, ClinicId = inv.ClinicId, PatientId = inv.ChildId,
                ActionCode = LogCode,
                Description = $"{name} ungiven by the doctor. {what}" + (inv.IsConfirmedByDoctor ? " (already confirmed)" : ""),
                Notes = JsonConvert.SerializeObject(detail),
                ActionDate = DateTime.UtcNow
            });
            FinancialAudit.Stamp(db, "InvoiceUngive", doctorId: inv.DoctorId, clinicId: inv.ClinicId, childId: inv.ChildId,
                scheduleId: dose.Id, invoiceSubmissionId: inv.Id, amount: oldTotal - (cancelled ? 0m : inv.TotalAmount), detail: detail);
        }

        // Cancels the printed invoice (the QR code) of an ungiven dose. It used to look the row up by the DoctorId in the
        // request, which no app sends on an ungive, so nothing was ever cancelled.
        // wholeNumber: a doctor ungive changes the invoice, so the paper that lists this dose is wrong for every dose on it.
        // A PA or manager ungive leaves the invoice for the doctor to decide and cancels only its own row, which
        // UngiveReversalGuard.RelinkOnRegive restores.
        public static void CancelPrintedInvoice(Context db, Schedule dose, DateTime? givenDate, bool hadInvoice, bool wholeNumber)
        {
            var rows = db.Invoices.Where(i => i.ChildId == dose.ChildId && i.DoseId == dose.DoseId && !i.IsVoided).ToList();
            if (rows.Count == 0) return;

            // A repeating dose (Flu, Typhoid) has one DoseId for every year. If this one was never invoiced, or the
            // number is from a year before it was given, the paper belongs to an earlier dose.
            var repeated = db.Schedules.Any(s => s.ChildId == dose.ChildId && s.DoseId == dose.DoseId && s.Id != dose.Id && s.IsDone);
            if (repeated)
                rows = rows.Where(r => hadInvoice && givenDate.HasValue && NumberYear(r.InvoiceId) >= givenDate.Value.Year).ToList();

            if (wholeNumber)
            {
                var numbers = rows.Select(r => r.InvoiceId).Where(n => !string.IsNullOrEmpty(n)).Distinct().ToList();
                rows = rows.Concat(db.Invoices.Where(i => i.ChildId == dose.ChildId && numbers.Contains(i.InvoiceId) && !i.IsVoided).ToList())
                    .Distinct().ToList();
            }
            foreach (var r in rows) { r.IsVoided = true; r.SupersededBy = "UNGIVEN"; }
        }

        // 26004857 -> 2026. 0 when it is not one of our numbers.
        private static int NumberYear(string? number) =>
            number != null && number.Length > 2 && int.TryParse(number.Substring(0, 2), out var yy) ? 2000 + yy : 0;

        private static List<InvoiceAmendment> PendingAmendments(Context db, long invoiceId) =>
            db.InvoiceAmendments.Where(x => x.InvoiceSubmissionId == invoiceId && !x.IsApprovedByDoctor && !x.IsRejectedByDoctor).ToList();

        private static string DoseName(Context db, Schedule dose) =>
            dose.Dose?.Name ?? db.Doses.Where(d => d.Id == dose.DoseId).Select(d => d.Name).FirstOrDefault() ?? $"Dose {dose.DoseId}";
    }
}
