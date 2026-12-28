using Microsoft.EntityFrameworkCore;
using VaccineAPI.Models;

namespace VaccineAPI.Services
{
    // What must happen around a PA assignment when it moves or ends (PA_ASSIGN_FIXES_SPEC.md):
    // the "refused at home" report closes, the linked home booking follows, and the people involved are told.
    // Everything here only adds to the change tracker. The caller saves.
    public static class VisitFollowThrough
    {
        // Refusal statuses beside Pending / Approved / Rejected. Any of them means "decided, nothing to approve".
        public const string RefusalReassigned = "Reassigned", RefusalMoved = "Moved", RefusalClosed = "Closed";

        // R1: a report belongs to the PA and the day it was made for. Once either changes it must not stay
        // approvable: approving it later would un-give the new PA's vaccines.
        public static async Task CloseRefusals(Context db, PAAssignment a, string status, string actorType, long actorId, string text)
        {
            var open = await db.VaccineRefusals.Where(r => r.AssignmentId == a.Id && r.Status == "Pending").ToListAsync();
            foreach (var r in open)
            {
                r.Status = status;
                r.ResolvedAt = DateTime.UtcNow;
                AssignmentAudit.Add(db, "RefusalClosed", a, actorType, actorId, text, r.Reason);
            }
        }

        // The day the family expects the visit: the PA visit's own date, else the day they asked for.
        public static DateTime? VisitDay(PAAssignment a, Booking? b) => (a.TargetDate ?? b?.PreferredDate)?.Date;

        public static string DayText(DateTime d) => d.ToString("ddd dd MMM", System.Globalization.CultureInfo.InvariantCulture);

        // R4: the assignment ended without a visit, so its confirmed booking waits for the doctor again and the
        // "visit is tomorrow" reminder stops. A past day is left as history. True = the booking went back to Pending.
        public static async Task<bool> ReopenBooking(Context db, PAAssignment a, DateTime pktToday)
        {
            if (!a.BookingId.HasValue) return false;
            var b = await db.Bookings.FirstOrDefaultAsync(x => x.Id == a.BookingId.Value);
            if (b == null || b.Status != "Confirmed") return false;
            var day = VisitDay(a, b);
            if (day.HasValue && day.Value < pktToday.Date) return false;
            if (await db.PAAssignments.AnyAsync(x => x.BookingId == b.Id && x.Id != a.Id && !x.IsCancelled)) return false;
            b.Status = "Pending";
            b.UpdatedAt = DateTime.UtcNow;
            return true;
        }

        // R4: the PA (only when someone else cancelled) and the parent hear that the assignment is off.
        public static async Task TellAssignmentCancelled(Context db, PAAssignment a, bool byPa, bool bookingReopened, DateTime pktToday)
        {
            var kid = await db.Childs.FindAsync(a.ChildId);
            var name = kid?.Name ?? "A patient";
            var booking = a.BookingId.HasValue ? await db.Bookings.FindAsync(a.BookingId.Value) : null;
            var day = VisitDay(a, booking);
            var on = day.HasValue ? " on " + DayText(day.Value) : "";

            if (!byPa)
                NotifyHelper.Add(db, "PaAssignmentRemoved", "PA", a.PersonalAssistantId, "Visit cancelled",
                    $"The doctor cancelled {name}'s visit{on}. You do not need to go.", a.ChildId, a.ClinicId);

            // The parent was never told about an automatic assignment, and a past day is no news to them.
            if (kid == null || a.IsAutoCreated || (day.HasValue && day.Value < pktToday.Date)) return;
            if (a.IsScheduledVisit)
                NotifyHelper.Add(db, "VisitChanged", "PARENT", kid.UserId, "Home visit cancelled",
                    bookingReopened
                        ? $"{name}'s home visit{on} will not take place as planned. The clinic will confirm a new visit with you."
                        : $"{name}'s home visit{on} has been cancelled.", a.ChildId, a.ClinicId);
            // The same PA may still look after this child's other vaccines.
            else if (!await db.PAAssignments.AnyAsync(x => x.Id != a.Id && x.ChildId == a.ChildId && x.PersonalAssistantId == a.PersonalAssistantId
                && !x.IsCancelled && !x.IsCompleted && !x.IsCashConfirmedByDoctor))
            {
                var pa = await db.PersonalAssistant.FindAsync(a.PersonalAssistantId);
                NotifyHelper.Add(db, "VisitChanged", "PARENT", kid.UserId, "Vaccine companion update",
                    $"{pa?.Name ?? "Your vaccine companion"} is no longer looking after {name}'s vaccines.", a.ChildId, a.ClinicId);
            }
        }

        // R3: the clinic cancelled a home booking. Its assignment is called off when nothing is given or paid;
        // otherwise it stays with the PA, because given doses and collected cash must keep an owner.
        // Returns the PAs whose visit was called off and the PAs who still hold one, for the doctor's message.
        public static async Task<(List<string> CalledOff, List<string> StillWith)> BookingCancelled(Context db, Booking b, string actorType, long actorId)
        {
            var calledOff = new List<string>();
            var stillWith = new List<string>();
            var open = await db.PAAssignments
                .Where(a => a.BookingId == b.Id && !a.IsCancelled && !a.IsCompleted && !a.IsCashConfirmedByDoctor)
                .ToListAsync();
            foreach (var a in open)
            {
                var started = a.InvoiceSubmissionId.HasValue || await db.PAAssignmentSchedules
                    .Where(l => l.AssignmentId == a.Id)
                    .Join(db.Schedules, l => l.ScheduleId, s => s.Id, (l, s) => s)
                    .AnyAsync(s => s.IsDone || s.IsPaymentCollected);
                var kid = await db.Childs.FindAsync(a.ChildId);
                var name = kid?.Name ?? "A patient";
                var day = VisitDay(a, b);
                var on = day.HasValue ? " on " + DayText(day.Value) : "";
                var pa = await db.PersonalAssistant.FindAsync(a.PersonalAssistantId);
                (started ? stillWith : calledOff).Add(pa?.Name ?? "The PA");
                if (started)
                {
                    NotifyHelper.Add(db, "PaVisitChanged", "PA", a.PersonalAssistantId, "Home booking cancelled",
                        $"{name}'s home booking{on} is cancelled. Vaccines or payment are already recorded, so the doctor will decide what happens to this visit.",
                        a.ChildId, a.ClinicId);
                    AssignmentAudit.Add(db, "BookingCancelled", a, actorType, actorId, "Home booking cancelled; the visit stays with the PA because it has started", b.DoctorComment);
                    continue;
                }
                a.IsCancelled = true;
                a.CancelledAt = DateTime.UtcNow;
                a.CancelReason = "Home booking cancelled";
                a.CancelledBy = "BOOKING";
                await CloseRefusals(db, a, RefusalClosed, actorType, actorId, "Refusal report closed: the home booking was cancelled");
                AssignmentAudit.Add(db, "Cancelled", a, actorType, actorId, "Assignment cancelled with its home booking", b.DoctorComment);
                NotifyHelper.Add(db, "PaAssignmentRemoved", "PA", a.PersonalAssistantId, "Visit cancelled",
                    $"{name}'s home booking{on} is cancelled. You do not need to go.", a.ChildId, a.ClinicId);
            }
            return (calledOff.Distinct().ToList(), stillWith.Distinct().ToList());
        }

        // Confirms a pending booking and tells the parent. The day is named only when it is not the day they asked for.
        public static async Task ConfirmBooking(Context db, Booking b, string? doctorComment, DateTime? visitDay)
        {
            b.Status = "Confirmed";
            b.UpdatedAt = DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(doctorComment)) b.DoctorComment = doctorComment;
            var otherDay = visitDay.HasValue && b.PreferredDate?.Date != visitDay.Value.Date;
            db.Notifications.Add(new Notification
            {
                Type = "BookingConfirmed",
                RecipientType = "PARENT",
                RecipientId = b.ParentUserId,
                BookingId = b.Id,
                ChildId = b.ChildId,
                ClinicId = b.ClinicId,
                Title = "Booking Confirmed",
                Message = "Your " + (b.Type == "HomeBooked" ? "home visit" : "clinic visit") +
                    " booking for " + b.ChildName + " has been confirmed" + (otherDay ? " for " + DayText(visitDay!.Value) : "") + "." +
                    (string.IsNullOrEmpty(b.DoctorComment) ? "" : " Note: " + b.DoctorComment),
                IsRead = false,
                CreatedAt = DateTime.UtcNow
            });
            await BookingTwins.DismissPendingTwins(db, b);
        }

        // R2, for a caller that did not say which booking the visit is for: the child's pending home booking whose
        // day is closest to the visit. Null when the visit only holds vaccines given before yesterday (a PA sent to
        // collect an old payment is not going for the new booking).
        public static async Task<Booking?> BookingFor(Context db, long childId, List<long> doseIds, DateTime? visitDate, DateTime pktToday)
        {
            var pending = await db.Bookings
                .Where(b => b.ChildId == childId && b.Type == "HomeBooked" && b.Status == "Pending")
                .ToListAsync();
            var ids = pending.Select(b => (long?)b.Id).ToList();
            var held = await db.PAAssignments.Where(a => ids.Contains(a.BookingId) && !a.IsCancelled).Select(a => a.BookingId).ToListAsync();
            pending = pending.Where(b => !held.Contains(b.Id)).ToList();
            if (pending.Count == 0) return null;
            var doses = await db.Schedules.Where(s => doseIds.Contains(s.Id) && s.ChildId == childId)
                .Select(s => new { s.IsDone, s.GivenDate, s.Date }).ToListAsync();
            var yesterday = pktToday.Date.AddDays(-1);
            if (doses.Count > 0 && doses.All(s => s.IsDone && s.GivenDate.HasValue && s.GivenDate.Value.Date < yesterday)) return null;
            var day = (visitDate ?? doses.Select(s => (DateTime?)s.Date).OrderBy(d => d).FirstOrDefault() ?? pktToday).Date;
            return pending.OrderBy(b => Math.Abs(((b.PreferredDate ?? b.CreatedAt).Date - day).TotalDays)).First();
        }
    }
}
