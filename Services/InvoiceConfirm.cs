using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using VaccineAPI.Models;

namespace VaccineAPI.Services
{
    // What "the doctor confirms this invoice" does. One place for both callers: Schedule/confirm-invoice (one
    // invoice) and PaymentProof/{id}/confirm (every invoice of one transfer).
    public static class InvoiceConfirm
    {
        // Why this unconfirmed invoice cannot be confirmed now, or null. Changes nothing.
        public static string? Refusal(Context db, InvoiceSubmission inv)
        {
            if (inv.InvoiceStatus == "Cancelled")
                return "This invoice was cancelled, so there is nothing to confirm. Refresh the page.";

            // A PA ungave a dose on this invoice and the doctor has not decided it, and the dose is still not given:
            // the invoice has no vaccine behind it, so it cannot be confirmed until that request is decided.
            if (UngiveReversalGuard.PendingUngiveLogIdsForInvoice(db, inv.Id, inv.ChildId).Count > 0)
                return "A PA ungave a vaccine on this invoice and the request is still pending. Approve or reject it under Pending Reversal Approvals first.";

            // A given, paid dose of this visit is not linked to any invoice: confirming would close the visit
            // while that money has no invoice behind it. Re-download the invoice so it links first.
            if (UngiveReversalGuard.UnlinkedPaidDosesOfInvoiceOwners(db, inv.Id).Count > 0)
                return "A given, paid vaccine of this visit is not linked to an invoice. Re-issue the invoice so it links, then confirm.";
            return null;
        }

        // Call after Refusal returned null. Caller saves.
        public static void Apply(Context db, InvoiceSubmission inv, long doctorId, long? callerUserId, decimal? bankAmount)
        {
            inv.IsConfirmedByDoctor = true;
            inv.ConfirmedAt = DateTime.UtcNow;
            // Online payments: "Amount you see in the bank app" from the Confirm box (spec D8). Bulk confirm sends none.
            if (bankAmount.HasValue && bankAmount.Value >= 0)
            {
                inv.BankAmount = Math.Round(bankAmount.Value, 2);
                inv.BankAmountByUserId = AuthContext.Current != null ? AuthContext.Current.UserId : callerUserId;
                inv.BankAmountAt = DateTime.UtcNow;
            }

            var confirmOwners = AssignmentResolver.OwnersOfInvoice(db, inv.Id).Where(a => !a.IsCashConfirmedByDoctor).ToList();
            var closedNow = CloseSettledOwners(db, inv);
            if (confirmOwners.Count == 0) confirmOwners = closedNow;
            FinancialAudit.Stamp(db, "Confirm", doctorId: doctorId, clinicId: inv.ClinicId, childId: inv.ChildId,
                invoiceSubmissionId: inv.Id, amount: inv.TotalAmount, claimedPaId: inv.PaId);
            var confirmActor = AssignmentAudit.ActorFromUser(db, callerUserId, doctorId);
            foreach (var a in confirmOwners)
                AssignmentAudit.Add(db, "Confirmed", a, confirmActor.Type, confirmActor.Type == "DOCTOR" ? a.DoctorId : confirmActor.Id,
                    "Invoice " + inv.Id + " confirmed, " + inv.TotalAmount.ToString("0")
                    + (closedNow.Any(c => c.Id == a.Id) ? ". Assignment closed." : ""),
                    null, new { invoiceId = inv.Id, amount = inv.TotalAmount });
        }

        // Closes (cash-confirmed + completed) every OPEN assignment that owns this invoice and is
        // fully settled. Owners are resolved through the pin table (and the assignment's invoice
        // hint), never "the child's newest open assignment": confirming invoice A must not close
        // the sibling assignment for group B. An assignment is settled when every one of its
        // pinned GIVEN doses with an amount is on a doctor-confirmed invoice (this one counts).
        // Returns the assignments closed. Caller saves.
        public static List<PAAssignment> CloseSettledOwners(Context db, InvoiceSubmission inv)
        {
            var closed = new List<PAAssignment>();
            var owners = AssignmentResolver.OwnersOfInvoice(db, inv.Id)
                .Where(a => !a.IsCashConfirmedByDoctor).ToList();
            if (owners.Count == 0)
            {
                // Sync-gap self-heal (2026-09-18 stuck-assignment class) kept, but exact: the open
                // assignment pinning a dose of this invoice's own group.
                var invDoses = db.Schedules.Where(x => x.InvoiceSubmissionId == inv.Id).ToList();
                owners = AssignmentResolver.OpenOwnersOfDoses(db, inv.ChildId, invDoses);
            }
            foreach (var a in owners)
            {
                var pinnedDoses = (from l in db.PAAssignmentSchedules
                                   join sc in db.Schedules on l.ScheduleId equals sc.Id
                                   where l.AssignmentId == a.Id
                                   select sc).ToList();
                var settled = pinnedDoses
                    .Where(x => x.IsDone && (x.Amount ?? 0) > 0)
                    .All(x => x.InvoiceSubmissionId == inv.Id
                              || (x.InvoiceSubmissionId.HasValue
                                  && db.InvoiceSubmissions.Any(i => i.Id == x.InvoiceSubmissionId.Value && i.IsConfirmedByDoctor)));
                if (!settled) continue;
                a.IsCashConfirmedByDoctor = true;
                a.CashConfirmedAt = DateTime.UtcNow;
                if (!a.IsCompleted)
                {
                    a.IsCompleted = true;
                    a.CompletedAt = DateTime.UtcNow;
                }
                if (!a.InvoiceSubmissionId.HasValue)
                    a.InvoiceSubmissionId = inv.Id;
                db.Entry(a).State = EntityState.Modified;
                closed.Add(a);
            }
            return closed;
        }
    }
}
