using System;
using System.Collections.Generic;
using System.Linq;
using VaccineAPI.Models;

namespace VaccineAPI.Services
{
    // INVOICE_FLOW_SPEC.md 4a and 4b (owner, 2026-12-27).
    public static class InvoiceRules
    {
        public const string FeePastDateMsg =
            "Charge fee is only for a vaccine given today. For a past date, ask the doctor.";

        // 4a: a PA or manager may start a fee-only invoice only for doses given today (Pakistan day). OHF = given, no
        // brand, not a "had the disease" record. A visit with any clinic-stock dose is a normal invoice: not affected.
        public static bool StaffFeeBlocked(IEnumerable<Schedule> doses, long? paId, long? managerId, DateTime today)
        {
            if (!VisitReversal.IsPaOrManager(paId, managerId)) return false;
            var given = doses.Where(d => d.IsDone && d.IsDisease != true).ToList();
            return given.Count > 0
                && given.All(d => !(d.BrandId > 0))
                && given.Any(d => d.GivenDate == null || d.GivenDate.Value.Date != today.Date);
        }

        // 4b: the doctor voids an unpaid invoice. The doses stay given and return to "no invoice".
        // Null = done (the caller saves), otherwise the reason it was refused. Nothing is changed on a refusal.
        public static string? Void(Context db, long doctorId, long childId, ICollection<long> scheduleIds)
        {
            var asked = db.Schedules.Where(s => s.ChildId == childId && scheduleIds.Contains(s.Id)).ToList();
            var ids = asked.Where(s => s.InvoiceSubmissionId.HasValue).Select(s => s.InvoiceSubmissionId!.Value).Distinct().ToList();
            var invoices = db.InvoiceSubmissions
                .Where(i => ids.Contains(i.Id) && i.ChildId == childId && i.InvoiceStatus != "Cancelled").ToList();
            if (invoices.Count == 0)
                return "This invoice is not linked to its visit. Open Edit & regenerate and save it once, then void it.";
            if (invoices.Any(i => i.DoctorId != doctorId))
                return "Not authorised to void this invoice.";
            if (invoices.Any(i => i.IsConfirmedByDoctor))
                return "The cash for this invoice is already confirmed, so it cannot be voided.";

            var liveIds = invoices.Select(i => i.Id).ToList();
            var doses = db.Schedules.Where(s => s.InvoiceSubmissionId.HasValue && liveIds.Contains(s.InvoiceSubmissionId.Value)).ToList();
            if (doses.Any(d => d.IsPaymentCollected))
                return "A payment is recorded on this invoice, so it cannot be voided.";

            foreach (var inv in invoices)
            {
                inv.InvoiceStatus = "Cancelled";
                inv.HasPendingAmendment = false;
                inv.PendingHandover = false;
                foreach (var am in db.InvoiceAmendments.Where(x => x.InvoiceSubmissionId == inv.Id
                             && !x.IsApprovedByDoctor && !x.IsRejectedByDoctor).ToList())
                    am.IsRejectedByDoctor = true;

                // The visit's assignment stays open: its doses are still given and still need an invoice.
                foreach (var a in db.PAAssignments.Where(a => a.InvoiceSubmissionId == inv.Id).ToList())
                {
                    a.InvoiceSubmissionId = null;
                    AssignmentAudit.Add(db, "InvoiceVoided", a, "DOCTOR", doctorId,
                        $"Invoice Rs. {inv.TotalAmount:N0} voided by doctor", null, new { invoiceId = inv.Id, amount = inv.TotalAmount });
                }

                db.PaActivityLogs.Add(new PaActivityLog
                {
                    PaId = inv.PaId, DoctorId = doctorId, ClinicId = inv.ClinicId, PatientId = childId,
                    ActionCode = "InvoiceVoided",
                    Description = $"Invoice Rs. {inv.TotalAmount:N0} voided by doctor",
                    Notes = $"InvoiceSubmissionId: {inv.Id}",
                    ActionDate = DateTime.UtcNow
                });
                FinancialAudit.Stamp(db, "InvoiceVoid", doctorId: doctorId, clinicId: inv.ClinicId, childId: childId,
                    invoiceSubmissionId: inv.Id, amount: inv.TotalAmount);
                if (inv.PaId.HasValue)
                    NotifyHelper.Add(db, "InvoiceVoided", "PA", inv.PaId.Value, "Invoice voided",
                        $"The doctor voided an invoice of Rs. {inv.TotalAmount:N0}. You do not owe it.", childId, inv.ClinicId);
            }

            // The numbered PDF may already be with the parent: its QR must say cancelled, not 404.
            var doseIds = doses.Select(d => d.DoseId).Distinct().ToList();
            foreach (var row in db.Invoices.Where(i => i.ChildId == childId && i.DoctorId == doctorId
                         && doseIds.Contains(i.DoseId) && !i.IsVoided).ToList())
            {
                row.IsVoided = true;
                row.SupersededBy = "VOIDED";
            }
            foreach (var d in doses) { d.InvoiceSubmissionId = null; d.Amount = null; }
            return null;
        }
    }
}
