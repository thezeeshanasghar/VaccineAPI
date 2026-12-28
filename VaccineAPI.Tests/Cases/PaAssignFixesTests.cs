using AutoMapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using VaccineAPI.Controllers;
using VaccineAPI.ModelDTO;
using VaccineAPI.Models;
using VaccineAPI.Services;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases;

/// <summary>
/// PA_ASSIGN_FIXES_SPEC.md (owner's decisions, 2026-12-28): a refusal report ends with a reassign, a home booking
/// follows its PA visit both ways, everyone involved is told, and Reassign can also mean a new date or time.
/// </summary>
public class PaAssignFixesTests
{
    private static readonly DateTime Today = StockWorld.Today;

    private sealed class Fx
    {
        public long ChildId, ParentId, Atif, Sapna, Dose1, Dose2, DoctorUserId;
        public string Stamp = "";
    }

    private static PAAssignmentController Ctl(Context db) =>
        new PAAssignmentController(db, new InventoryTransactionService(db), new ConfigurationBuilder().Build());

    private static BookingController Bookings(Context db) =>
        new BookingController(db, new MapperConfiguration(c => c.AddProfile<VaccineAPI.AutoMapperProfile>()).CreateMapper());

    private static Fx Seed(StockWorld w)
    {
        using var db = w.NewContext();
        long Pa(string name)
        {
            var u = new User { MobileNumber = "34" + Guid.NewGuid().ToString("N")[..8], Password = "x", UserType = "PA", CountryCode = "92" };
            db.Users.Add(u); db.SaveChanges();
            var pa = new PersonalAssistant { Name = name, DoctorId = w.DoctorId, UserId = u.Id, IsVerified = true };
            db.PersonalAssistant.Add(pa); db.SaveChanges();
            return pa.Id;
        }
        var doctorUserId = db.Doctors.Single(d => d.Id == w.DoctorId).UserId;
        return new Fx
        {
            ChildId = w.ChildId, ParentId = db.Childs.Single(c => c.Id == w.ChildId).UserId, Atif = Pa("Atif"), Sapna = Pa("Sapna"),
            Dose1 = w.Schedule1Id, Dose2 = w.Schedule2Id, DoctorUserId = doctorUserId,
            Stamp = db.Users.Single(u => u.Id == doctorUserId).SecurityStamp
        };
    }

    private static long Booking(StockWorld w, Fx f, DateTime day, string status = "Pending", string type = "HomeBooked")
    {
        using var db = w.NewContext();
        var b = new Booking
        {
            ChildId = f.ChildId, ParentUserId = f.ParentId, ClinicId = w.ClinicA, DoctorId = w.DoctorId, ChildName = "Kid",
            Type = type, Status = status, PreferredDate = day, Vaccines = "Dose 1", Address = "House 4, Street 9", City = "Gujranwala",
            Location = "https://maps.example/x", Comments = "Ring the bell twice", CreatedAt = DateTime.UtcNow
        };
        db.Bookings.Add(b); db.SaveChanges();
        return b.Id;
    }

    private static IActionResult Create(StockWorld w, Fx f, long paId, Action<CreateAssignmentDto>? tweak = null)
    {
        var dto = new CreateAssignmentDto
        {
            DoctorId = w.DoctorId, ClinicId = w.ClinicA, PersonalAssistantId = paId, ChildId = f.ChildId,
            ScheduleIds = new List<long> { f.Dose1 }, GroupScheduleIds = new List<long> { f.Dose1 },
            CallerUserId = f.DoctorUserId, SecurityStamp = f.Stamp
        };
        tweak?.Invoke(dto);
        using var db = w.NewContext();
        return Ctl(db).Create(dto).GetAwaiter().GetResult();
    }

    private static long Created(IActionResult r)
    {
        var o = Result.Of(r);
        Assert.True(o.IsSuccess, o.Message);
        return (long)Result.Prop(r, "ResponseData", "Id")!;
    }

    private static IActionResult Reassign(StockWorld w, Fx f, long asgId, long paId, Action<ReassignDto>? tweak = null)
    {
        var dto = new ReassignDto { NewPaId = paId, CallerUserId = f.DoctorUserId, SecurityStamp = f.Stamp };
        tweak?.Invoke(dto);
        using var db = w.NewContext();
        return Ctl(db).Reassign(asgId, dto).GetAwaiter().GetResult();
    }

    private static void Refuse(StockWorld w, long asgId, long paId)
    {
        using var db = w.NewContext();
        var o = Result.Of(Ctl(db).RequestRefusal(asgId, new CancelAssignmentDto { CallerType = "PA", CallerId = paId, Reason = "Fever" }).GetAwaiter().GetResult());
        Assert.True(o.IsSuccess, o.Message);
    }

    // Gives a dose on paper with an invoice, the way a visit looks after "paperwork first".
    private static void GiveWithInvoice(StockWorld w, Fx f, long asgId, long doseId, DateTime? givenOn = null)
    {
        using var db = w.NewContext();
        var asg = db.PAAssignments.Single(a => a.Id == asgId);
        var inv = new InvoiceSubmission { ChildId = f.ChildId, DoctorId = w.DoctorId, ClinicId = w.ClinicA, PaId = asg.PersonalAssistantId, TotalAmount = 100, SubmittedAt = DateTime.UtcNow };
        db.InvoiceSubmissions.Add(inv); db.SaveChanges();
        var s = db.Schedules.Single(x => x.Id == doseId);
        s.IsDone = true; s.GivenDate = givenOn ?? Today; s.DoneAt = DateTime.UtcNow; s.GivenByPaId = asg.PersonalAssistantId;
        s.PaymentCollectorPaId = asg.PersonalAssistantId; s.InvoiceSubmissionId = inv.Id;
        asg.InvoiceSubmissionId = inv.Id;
        db.SaveChanges();
    }

    private static T Read<T>(StockWorld w, Func<Context, T> q) { using var db = w.NewContext(); return q(db); }
    private static List<Notification> Notes(StockWorld w, string type, string to) =>
        Read(w, db => db.Notifications.Where(n => n.Type == type && n.RecipientType == to).ToList());

    // ---- R1: a refusal report ends when the visit moves on

    [Fact]
    public void Reassign_clears_the_old_refusal_and_approving_it_never_touches_the_new_PAs_vaccines()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var asg = Created(Create(w, f, f.Atif));
        GiveWithInvoice(w, f, asg, f.Dose1);
        Refuse(w, asg, f.Atif);
        Assert.True(Result.Of(Reassign(w, f, asg, f.Sapna)).IsSuccess);

        Assert.Equal("Reassigned", Read(w, db => db.VaccineRefusals.Single().Status));
        using (var db = w.NewContext())
        {
            var list = (System.Collections.IEnumerable)Result.Prop(Ctl(db).GetPendingRefusals(w.DoctorId).GetAwaiter().GetResult(), "ResponseData")!;
            Assert.Empty(list.Cast<object>());
        }
        using (var db = w.NewContext())
            Assert.False(Result.Of(Ctl(db).ApproveRefusal(asg, w.DoctorId).GetAwaiter().GetResult()).IsSuccess);
        Assert.True(Read(w, db => db.Schedules.Single(s => s.Id == f.Dose1).IsDone));
        Assert.Single(Read(w, db => db.InvoiceSubmissions.ToList()));
    }

    [Fact]
    public void A_report_already_stuck_on_a_reassigned_visit_is_hidden_and_cannot_reverse_anything()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var asg = Created(Create(w, f, f.Atif));
        GiveWithInvoice(w, f, asg, f.Dose1);
        Assert.True(Result.Of(Reassign(w, f, asg, f.Sapna)).IsSuccess);
        using (var db = w.NewContext())   // the row as it was left before this fix
        {
            db.VaccineRefusals.Add(new VaccineRefusal { AssignmentId = asg, ChildId = f.ChildId, DoctorId = w.DoctorId, PaId = f.Atif, Status = "Pending" });
            db.SaveChanges();
        }
        using (var db = w.NewContext())
        {
            var list = (System.Collections.IEnumerable)Result.Prop(Ctl(db).GetPendingRefusals(w.DoctorId).GetAwaiter().GetResult(), "ResponseData")!;
            Assert.Empty(list.Cast<object>());
        }
        using (var db = w.NewContext())
        {
            var o = Result.Of(Ctl(db).ApproveRefusal(asg, w.DoctorId).GetAwaiter().GetResult());
            Assert.False(o.IsSuccess);
            Assert.Contains("already reassigned", o.Message);
        }
        Assert.True(Read(w, db => db.Schedules.Single(s => s.Id == f.Dose1).IsDone));
        Assert.Equal("Closed", Read(w, db => db.VaccineRefusals.Single().Status));
    }

    [Fact]
    public void Another_date_with_the_same_PA_clears_the_report_and_keeps_one_assignment()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var asg = Created(Create(w, f, f.Atif, d => { d.IsScheduledVisit = true; d.TargetDate = Today; }));
        Refuse(w, asg, f.Atif);
        var r = Reassign(w, f, asg, f.Atif, d => { d.IsScheduledVisit = true; d.TargetDate = Today.AddDays(2); d.WindowStart = "15:00"; d.Area = "DHA"; });
        Assert.True(Result.Of(r).IsSuccess, Result.Of(r).Message);
        Assert.Equal(asg, (long)Result.Prop(r, "ResponseData", "NewAssignmentId")!);
        var a = Read(w, db => db.PAAssignments.Single());
        Assert.False(a.IsCancelled);
        Assert.Equal(Today.AddDays(2), a.TargetDate);
        Assert.Equal(new TimeSpan(15, 0, 0), a.WindowStart);
        Assert.Equal("DHA", a.Area);
        Assert.Equal("Moved", Read(w, db => db.VaccineRefusals.Single().Status));
        Assert.Single(Notes(w, "PaVisitChanged", "PA"));
        Assert.Equal($"Kid's home visit is now on {VisitFollowThrough.DayText(Today.AddDays(2))}, 3:00 pm.", Notes(w, "VisitChanged", "PARENT").Single().Message);
        // The pin did not move or double.
        Assert.Equal(asg, Read(w, db => db.PAAssignmentSchedules.Single().AssignmentId));
    }

    [Fact]
    public void Same_PA_with_nothing_changed_is_refused_and_the_report_stays()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var asg = Created(Create(w, f, f.Atif, d => d.TargetDate = Today));
        Refuse(w, asg, f.Atif);
        var o = Result.Of(Reassign(w, f, asg, f.Atif, d => d.TargetDate = Today));
        Assert.False(o.IsSuccess);
        Assert.Contains("change the date or time", o.Message);
        Assert.Equal("Pending", Read(w, db => db.VaccineRefusals.Single().Status));
    }

    [Fact]
    public void A_report_that_is_still_open_can_be_approved_and_reverses_the_visit()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var asg = Created(Create(w, f, f.Atif));
        GiveWithInvoice(w, f, asg, f.Dose1);
        Refuse(w, asg, f.Atif);
        using (var db = w.NewContext())
        {
            var o = Result.Of(Ctl(db).ApproveRefusal(asg, w.DoctorId).GetAwaiter().GetResult());
            Assert.True(o.IsSuccess, o.Message);
        }
        Assert.False(Read(w, db => db.Schedules.Single(s => s.Id == f.Dose1).IsDone));
        Assert.Equal("Approved", Read(w, db => db.VaccineRefusals.Single().Status));
    }

    [Fact]
    public void Take_back_and_a_date_change_also_clear_the_report()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var asg = Created(Create(w, f, f.Atif, d => d.TargetDate = Today));
        Refuse(w, asg, f.Atif);
        using (var db = w.NewContext())
            Ctl(db).SetTargetDate(asg, new SetTargetDateDto { DoctorId = w.DoctorId, TargetDate = Today.AddDays(1) }).GetAwaiter().GetResult();
        Assert.Equal("Moved", Read(w, db => db.VaccineRefusals.Single().Status));

        GiveWithInvoice(w, f, asg, f.Dose1);
        Refuse(w, asg, f.Atif);
        using (var db = w.NewContext())
        {
            var o = Result.Of(Ctl(db).TakeBack(asg, new TakeBackDto { CallerUserId = f.DoctorUserId, SecurityStamp = f.Stamp }).GetAwaiter().GetResult());
            Assert.True(o.IsSuccess, o.Message);
        }
        Assert.DoesNotContain(Read(w, db => db.VaccineRefusals.ToList()), r => r.Status == "Pending");
    }

    // ---- R2: the home booking and the visit are one thing

    [Fact]
    public void Assigning_from_the_patient_page_links_the_pending_home_booking_with_its_date()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var day = Today.AddDays(3);
        var bk = Booking(w, f, day);
        var asg = Created(Create(w, f, f.Atif));   // no booking, no date: what the patient page sends today
        var a = Read(w, db => db.PAAssignments.Single(x => x.Id == asg));
        Assert.Equal(bk, a.BookingId);
        Assert.Equal(day, a.TargetDate);
        Assert.True(a.IsScheduledVisit);
        Assert.Equal("Confirmed", Read(w, db => db.Bookings.Single().Status));
        Assert.DoesNotContain(" for " + VisitFollowThrough.DayText(day), Notes(w, "BookingConfirmed", "PARENT").Single().Message);
    }

    [Fact]
    public void The_doctors_own_date_wins_and_the_parent_is_told_that_day()
    {
        using var w = new StockWorld(); var f = Seed(w);
        Booking(w, f, Today.AddDays(3));
        var asg = Created(Create(w, f, f.Atif, d => d.TargetDate = Today.AddDays(4)));
        Assert.Equal(Today.AddDays(4), Read(w, db => db.PAAssignments.Single(x => x.Id == asg).TargetDate));
        Assert.Contains(" for " + VisitFollowThrough.DayText(Today.AddDays(4)), Notes(w, "BookingConfirmed", "PARENT").Single().Message);
    }

    [Fact]
    public void NoBooking_leaves_the_booking_pending_and_the_visit_plain()
    {
        using var w = new StockWorld(); var f = Seed(w);
        Booking(w, f, Today.AddDays(3));
        var asg = Created(Create(w, f, f.Atif, d => d.NoBooking = true));
        var a = Read(w, db => db.PAAssignments.Single(x => x.Id == asg));
        Assert.Null(a.BookingId);
        Assert.False(a.IsScheduledVisit);
        Assert.Null(a.TargetDate);
        Assert.Equal("Pending", Read(w, db => db.Bookings.Single().Status));
    }

    [Fact]
    public void Collecting_for_an_old_given_visit_does_not_take_the_new_booking()
    {
        using var w = new StockWorld(); var f = Seed(w);
        Booking(w, f, Today.AddDays(3));
        using (var db = w.NewContext())
        {
            var s = db.Schedules.Single(x => x.Id == f.Dose1);
            s.IsDone = true; s.GivenDate = Today.AddDays(-20); s.DoneAt = DateTime.UtcNow.AddDays(-20);
            db.SaveChanges();
        }
        var asg = Created(Create(w, f, f.Atif, d => d.ScheduleIds = new List<long>()));
        Assert.Null(Read(w, db => db.PAAssignments.Single(x => x.Id == asg).BookingId));
        Assert.Equal("Pending", Read(w, db => db.Bookings.Single().Status));
    }

    [Fact]
    public void A_booking_day_already_past_is_linked_without_a_date_and_a_back_dated_assign_still_works()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var bk = Booking(w, f, Today.AddDays(-2));
        var asg = Created(Create(w, f, f.Atif));
        var a = Read(w, db => db.PAAssignments.Single(x => x.Id == asg));
        Assert.Equal(bk, a.BookingId);
        Assert.Null(a.TargetDate);

        using var w2 = new StockWorld(); var f2 = Seed(w2);
        Booking(w2, f2, Today.AddDays(1));
        using (var db = w2.NewContext())
        {
            var s = db.Schedules.Single(x => x.Id == f2.Dose1); s.Date = Today.AddDays(-30); db.SaveChanges();
        }
        var asg2 = Created(Create(w2, f2, f2.Atif, d => d.TargetDate = Today.AddDays(-1)));
        Assert.False(Read(w2, db => db.PAAssignments.Single(x => x.Id == asg2).IsScheduledVisit));
    }

    // ---- R3: cancelling the booking

    [Fact]
    public void Cancelling_the_booking_calls_off_an_unstarted_visit_and_tells_the_PA()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var bk = Booking(w, f, Today.AddDays(1));
        var asg = Created(Create(w, f, f.Atif, d => { d.BookingId = bk; d.TargetDate = Today.AddDays(1); }));
        using (var db = w.NewContext())
        {
            var r = Bookings(db).CancelBooking(bk, new BookingActionDTO { DoctorComment = "Out of stock" }).GetAwaiter().GetResult();
            Assert.True(r.IsSuccess, r.Message);
            Assert.Equal("Booking cancelled. Atif's visit is cancelled too.", r.Message);
        }
        var a = Read(w, db => db.PAAssignments.Single(x => x.Id == asg));
        Assert.True(a.IsCancelled);
        Assert.Equal("BOOKING", a.CancelledBy);
        Assert.Contains(Notes(w, "PaAssignmentRemoved", "PA"), n => n.RecipientId == f.Atif && n.Message.Contains("home booking"));
        Assert.Equal("Cancelled", Read(w, db => db.Bookings.Single().Status));
        Assert.Single(Notes(w, "BookingCancelled", "PARENT"));
        Assert.Empty(Notes(w, "VisitChanged", "PARENT"));   // one message to the parent, not two
    }

    [Fact]
    public void Cancelling_the_booking_of_a_started_visit_leaves_it_with_the_PA_and_says_so()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var bk = Booking(w, f, Today);
        var asg = Created(Create(w, f, f.Atif, d => { d.BookingId = bk; d.TargetDate = Today; }));
        GiveWithInvoice(w, f, asg, f.Dose1);
        using (var db = w.NewContext())
        {
            var r = Bookings(db).CancelBooking(bk, new BookingActionDTO { DoctorComment = "" }).GetAwaiter().GetResult();
            Assert.True(r.IsSuccess);
            Assert.Contains("Atif still has this visit", r.Message);
        }
        Assert.False(Read(w, db => db.PAAssignments.Single(x => x.Id == asg).IsCancelled));
        Assert.True(Read(w, db => db.Schedules.Single(s => s.Id == f.Dose1).IsDone));
        Assert.Single(Notes(w, "PaVisitChanged", "PA"));
    }

    // ---- R4: cancelling the assignment

    [Fact]
    public void Doctor_cancel_tells_the_PA_and_the_parent_and_the_booking_waits_again()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var bk = Booking(w, f, Today.AddDays(1));
        var asg = Created(Create(w, f, f.Atif, d => { d.BookingId = bk; d.TargetDate = Today.AddDays(1); }));
        Assert.Single(Read(w, db => PushReminderService.BookingsForTomorrow(db, Today).GetAwaiter().GetResult()));
        using (var db = w.NewContext())
            Assert.True(Result.Of(Ctl(db).Cancel(asg, new CancelAssignmentDto { CallerType = "DOCTOR", CallerId = w.DoctorId }).GetAwaiter().GetResult()).IsSuccess);
        Assert.Equal("Pending", Read(w, db => db.Bookings.Single().Status));
        Assert.Contains(Notes(w, "PaAssignmentRemoved", "PA"), n => n.RecipientId == f.Atif);
        Assert.Contains("will not take place as planned", Notes(w, "VisitChanged", "PARENT").Single().Message);
        Assert.Empty(Read(w, db => PushReminderService.BookingsForTomorrow(db, Today).GetAwaiter().GetResult()));

        // The doctor picks another PA: the booking is confirmed again on the new visit.
        var second = Created(Create(w, f, f.Sapna));
        Assert.Equal(bk, Read(w, db => db.PAAssignments.Single(x => x.Id == second).BookingId));
        Assert.Equal("Confirmed", Read(w, db => db.Bookings.Single().Status));
    }

    [Fact]
    public void Cancelling_a_past_visit_changes_no_booking_and_does_not_bother_the_parent()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var bk = Booking(w, f, Today.AddDays(1));
        var asg = Created(Create(w, f, f.Atif, d => { d.BookingId = bk; d.TargetDate = Today.AddDays(1); }));
        using (var db = w.NewContext())
        {
            db.PAAssignments.Single(a => a.Id == asg).TargetDate = Today.AddDays(-5);
            db.Bookings.Single().PreferredDate = Today.AddDays(-5);
            db.SaveChanges();
        }
        using (var db = w.NewContext())
            Ctl(db).Cancel(asg, new CancelAssignmentDto { CallerType = "DOCTOR", CallerId = w.DoctorId }).GetAwaiter().GetResult();
        Assert.Equal("Confirmed", Read(w, db => db.Bookings.Single().Status));
        Assert.Empty(Notes(w, "VisitChanged", "PARENT"));
        Assert.Single(Notes(w, "PaAssignmentRemoved", "PA"));
    }

    [Fact]
    public void The_tomorrow_reminder_follows_the_PA_visit_not_the_day_the_parent_asked_for()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var bk = Booking(w, f, Today.AddDays(1));
        var asg = Created(Create(w, f, f.Atif, d => { d.BookingId = bk; d.TargetDate = Today.AddDays(3); }));
        Assert.Empty(Read(w, db => PushReminderService.BookingsForTomorrow(db, Today).GetAwaiter().GetResult()));
        var moved = Read(w, db => PushReminderService.BookingsForTomorrow(db, Today.AddDays(2)).GetAwaiter().GetResult());
        Assert.Equal($"bk1:{bk}:{Today.AddDays(3):yyyyMMdd}", moved.Single().Key);
        using (var db = w.NewContext()) { db.PAAssignments.Single(a => a.Id == asg).VisitCompletedAt = DateTime.UtcNow; db.SaveChanges(); }
        Assert.Empty(Read(w, db => PushReminderService.BookingsForTomorrow(db, Today.AddDays(2)).GetAwaiter().GetResult()));
    }

    [Fact]
    public void A_confirmed_booking_without_a_PA_still_gets_its_reminder_with_the_old_key()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var bk = Booking(w, f, Today.AddDays(1), "Confirmed", "ClinicBooked");
        Assert.Equal($"bk1:{bk}", Read(w, db => PushReminderService.BookingsForTomorrow(db, Today).GetAwaiter().GetResult()).Single().Key);
    }

    // ---- R5, R6

    [Fact]
    public void The_PA_gets_the_address_the_parent_typed()
    {
        using var w = new StockWorld(); var f = Seed(w);
        Booking(w, f, Today.AddDays(1));
        Created(Create(w, f, f.Atif));
        using var db = w.NewContext();
        var paUser = db.PersonalAssistant.Single(p => p.Id == f.Atif).UserId;
        var stamp = db.Users.Single(u => u.Id == paUser).SecurityStamp;
        var r = Ctl(db).GetByPA(f.Atif, paUser, stamp).GetAwaiter().GetResult();
        var row = ((System.Collections.IEnumerable)Result.Prop(r, "ResponseData")!).Cast<object>().Single();
        object? P(string n) => row.GetType().GetProperty(n)!.GetValue(row);
        Assert.Equal("House 4, Street 9", P("BookingAddress"));
        Assert.Equal("Gujranwala", P("BookingCity"));
        Assert.Equal("https://maps.example/x", P("BookingLocation"));
        Assert.Equal("Ring the bell twice", P("ParentComment"));
    }

    [Fact]
    public void Reassign_with_a_new_date_moves_the_visit_links_the_booking_and_tells_the_parent_once_who_and_when()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var asg = Created(Create(w, f, f.Atif, d => d.TargetDate = Today));
        var bk = Booking(w, f, Today.AddDays(2));
        var r = Reassign(w, f, asg, f.Sapna, d =>
        {
            d.IsScheduledVisit = true; d.TargetDate = Today.AddDays(2); d.WindowStart = "15:00"; d.Area = "DHA"; d.Notes = "Call first"; d.BookingId = bk;
        });
        Assert.True(Result.Of(r).IsSuccess, Result.Of(r).Message);
        var a = Read(w, db => db.PAAssignments.Single(x => !x.IsCancelled));
        Assert.Equal(f.Sapna, a.PersonalAssistantId);
        Assert.Equal(bk, a.BookingId);
        Assert.Equal("Call first", a.Notes);
        Assert.Equal("Confirmed", Read(w, db => db.Bookings.Single().Status));
        var told = Notes(w, "PaAssigned", "PARENT").OrderBy(n => n.Id).Last().Message;
        Assert.Contains("The home visit is now on " + VisitFollowThrough.DayText(Today.AddDays(2)) + ", 3:00 pm.", told);
        Assert.Contains("Visit is on", Notes(w, "PaNewAssignment", "PA").Last(n => n.RecipientId == f.Sapna).Message);
    }

    [Fact]
    public void Reassign_without_visit_fields_carries_the_old_visit_and_says_nothing_about_dates()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var asg = Created(Create(w, f, f.Atif, d => { d.IsScheduledVisit = true; d.TargetDate = Today.AddDays(1); d.WindowStart = "11:00"; d.Area = "Cantt"; }));
        Assert.True(Result.Of(Reassign(w, f, asg, f.Sapna)).IsSuccess);
        var a = Read(w, db => db.PAAssignments.Single(x => !x.IsCancelled));
        Assert.Equal(Today.AddDays(1), a.TargetDate);
        Assert.Equal(new TimeSpan(11, 0, 0), a.WindowStart);
        Assert.Equal("Cantt", a.Area);
        Assert.DoesNotContain("now on", Notes(w, "PaAssigned", "PARENT").OrderBy(n => n.Id).Last().Message);
    }

    [Fact]
    public void Reassign_refuses_a_booking_of_another_patient()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var asg = Created(Create(w, f, f.Atif));
        var o = Result.Of(Reassign(w, f, asg, f.Sapna, d => d.BookingId = 999));
        Assert.False(o.IsSuccess);
        Assert.False(Read(w, db => db.PAAssignments.Single().IsCancelled));
    }

    [Fact]
    public void The_refusal_list_carries_the_visit_and_the_booking_list_names_its_PA()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var bk = Booking(w, f, Today.AddDays(1));
        var asg = Created(Create(w, f, f.Atif, d => { d.BookingId = bk; d.TargetDate = Today.AddDays(1); d.WindowStart = "16:00"; d.Area = "DHA"; d.Notes = "Call first"; }));
        Refuse(w, asg, f.Atif);
        using (var db = w.NewContext())
        {
            var row = ((System.Collections.IEnumerable)Result.Prop(Ctl(db).GetPendingRefusals(w.DoctorId).GetAwaiter().GetResult(), "ResponseData")!).Cast<object>().Single();
            object? P(string n) => row.GetType().GetProperty(n)!.GetValue(row);
            Assert.Equal(Today.AddDays(1), P("TargetDate"));
            Assert.Equal("16:00", P("WindowStart"));
            Assert.Equal("DHA", P("Area"));
            Assert.Equal("Call first", P("Notes"));
            Assert.Equal(bk, P("BookingId"));
            Assert.Equal(false, P("HasGiven"));
        }
        using (var db = w.NewContext())
        {
            var b = Bookings(db).GetByDoctor(w.DoctorId, null, null).GetAwaiter().GetResult().ResponseData!.Single();
            Assert.Equal("Atif", b.PaName);
            Assert.Equal(Today.AddDays(1).ToString("yyyy-MM-dd"), b.PaVisitDate);
            Assert.Equal("16:00", b.PaVisitTime);
        }
        using (var db = w.NewContext())
        {
            var r = Ctl(db).Cancel(asg, new CancelAssignmentDto { CallerType = "DOCTOR", CallerId = w.DoctorId }).GetAwaiter().GetResult();
            Assert.Equal(true, Result.Prop(r, "BookingReopened"));
        }
        using (var db = w.NewContext())
            Assert.Equal("", Bookings(db).GetByDoctor(w.DoctorId, null, null).GetAwaiter().GetResult().ResponseData!.Single().PaName);
    }

    // ---- found in the review before go-live (2026-12-28)

    [Fact]
    public void Reassign_moves_a_visit_from_a_cancelled_booking_to_the_new_one_but_never_from_an_open_one()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var first = Booking(w, f, Today.AddDays(1));
        var asg = Created(Create(w, f, f.Atif, d => d.BookingId = first));
        var second = Booking(w, f, Today.AddDays(3));

        var no = Result.Of(Reassign(w, f, asg, f.Sapna, d => d.BookingId = second));
        Assert.False(no.IsSuccess);
        Assert.Contains("another home booking", no.Message);
        Assert.Equal("Pending", Read(w, db => db.Bookings.Single(b => b.Id == second).Status));

        using (var db = w.NewContext()) { db.Bookings.Single(b => b.Id == first).Status = "Cancelled"; db.SaveChanges(); }   // left as before this change
        Assert.True(Result.Of(Reassign(w, f, asg, f.Sapna, d => { d.BookingId = second; d.TargetDate = Today.AddDays(3); })).IsSuccess);
        Assert.Equal(second, Read(w, db => db.PAAssignments.Single(a => !a.IsCancelled).BookingId));
        Assert.Equal("Confirmed", Read(w, db => db.Bookings.Single(b => b.Id == second).Status));
    }

    [Fact]
    public void Reassign_with_a_booking_and_no_date_takes_the_parents_day_when_the_old_day_is_gone()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var asg = Created(Create(w, f, f.Atif));
        using (var db = w.NewContext()) { db.PAAssignments.Single().TargetDate = Today.AddDays(-4); db.SaveChanges(); }
        var bk = Booking(w, f, Today.AddDays(2));
        Assert.True(Result.Of(Reassign(w, f, asg, f.Sapna, d => d.BookingId = bk)).IsSuccess);
        Assert.Equal(Today.AddDays(2), Read(w, db => db.PAAssignments.Single(a => !a.IsCancelled).TargetDate));
    }

    [Fact]
    public void Emptied_guidelines_are_saved_from_the_sheet_and_kept_for_callers_that_do_not_show_them()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var asg = Created(Create(w, f, f.Atif, d => { d.TargetDate = Today; d.Notes = "Collect Rs 9,500"; }));
        Assert.True(Result.Of(Reassign(w, f, asg, f.Atif, d => { d.TargetDate = Today.AddDays(1); d.Notes = ""; })).IsSuccess);
        Assert.Equal("Collect Rs 9,500", Read(w, db => db.PAAssignments.Single().Notes));
        Assert.True(Result.Of(Reassign(w, f, asg, f.Atif, d => { d.IsScheduledVisit = false; d.Notes = ""; })).IsSuccess);
        Assert.Equal("", Read(w, db => db.PAAssignments.Single().Notes ?? ""));
        Assert.False(Result.Of(Reassign(w, f, asg, f.Atif, d => { d.IsScheduledVisit = false; d.Notes = ""; })).IsSuccess);
    }

    [Fact]
    public void Rejecting_a_report_whose_visit_has_moved_on_only_closes_it()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var asg = Created(Create(w, f, f.Atif));
        Assert.True(Result.Of(Reassign(w, f, asg, f.Sapna)).IsSuccess);
        using (var db = w.NewContext())
        {
            db.VaccineRefusals.Add(new VaccineRefusal { AssignmentId = asg, ChildId = f.ChildId, DoctorId = w.DoctorId, PaId = f.Atif, Status = "Pending" });
            db.SaveChanges();
        }
        using (var db = w.NewContext())
            Assert.False(Result.Of(Ctl(db).RejectRefusal(asg, new RejectCancelDto { DoctorId = w.DoctorId }).GetAwaiter().GetResult()).IsSuccess);
        Assert.Equal("Closed", Read(w, db => db.VaccineRefusals.Single().Status));
        Assert.Empty(Notes(w, "PaRefusalRejected", "PA"));
    }

    [Fact]
    public void The_parent_is_not_told_the_PA_is_gone_while_the_PA_still_has_other_vaccines()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var one = Created(Create(w, f, f.Atif));
        var two = Created(Create(w, f, f.Atif, d => { d.ScheduleIds = new List<long> { f.Dose2 }; d.GroupScheduleIds = new List<long> { f.Dose2 }; }));
        void Cancel(long id)
        {
            using var db = w.NewContext();
            var o = Result.Of(Ctl(db).Cancel(id, new CancelAssignmentDto { CallerType = "DOCTOR", CallerId = w.DoctorId }).GetAwaiter().GetResult());
            Assert.True(o.IsSuccess, o.Message);
        }
        Cancel(one);
        Assert.Empty(Notes(w, "VisitChanged", "PARENT"));
        Cancel(two);
        Assert.Contains("no longer looking after", Notes(w, "VisitChanged", "PARENT").Single().Message);
    }

    [Fact]
    public void Cancelling_a_booking_twice_tells_the_PA_once()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var bk = Booking(w, f, Today.AddDays(1));
        var asg = Created(Create(w, f, f.Atif, d => d.BookingId = bk));
        GiveWithInvoice(w, f, asg, f.Dose1);
        for (var i = 0; i < 2; i++)
        {
            using var db = w.NewContext();
            Assert.True(Bookings(db).CancelBooking(bk, new BookingActionDTO()).GetAwaiter().GetResult().IsSuccess);
        }
        Assert.Single(Notes(w, "PaVisitChanged", "PA"));
    }

    [Fact]
    public void A_visit_the_doctor_took_back_after_giving_gets_no_tomorrow_reminder()
    {
        using var w = new StockWorld(); var f = Seed(w);
        var bk = Booking(w, f, Today.AddDays(1));
        var asg = Created(Create(w, f, f.Atif, d => d.BookingId = bk));
        GiveWithInvoice(w, f, asg, f.Dose1);
        using (var db = w.NewContext())
        {
            var o = Result.Of(Ctl(db).TakeBack(asg, new TakeBackDto { CallerUserId = f.DoctorUserId, SecurityStamp = f.Stamp }).GetAwaiter().GetResult());
            Assert.True(o.IsSuccess, o.Message);
        }
        Assert.Empty(Read(w, db => PushReminderService.BookingsForTomorrow(db, Today).GetAwaiter().GetResult()));
    }
}
