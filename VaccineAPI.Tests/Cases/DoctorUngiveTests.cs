using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using VaccineAPI.Controllers;
using VaccineAPI.ModelDTO;
using VaccineAPI.Models;
using VaccineAPI.Services;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases;

/// <summary>
/// UNGIVE_GUARDS_SPEC.md section 4 (owner, 2026-12-28; live case: Hepatitis A 1 given January 2023 on a confirmed
/// invoice). A doctor ungive is never blocked by an invoice, and the invoice is never deleted. Requests carry no
/// DoctorId, exactly as VacDoc and the native apps send them.
/// </summary>
[Collection("AuthStatics")]
public class DoctorUngiveTests : IDisposable
{
    private readonly StockWorld w = new();
    public DoctorUngiveTests() { FeatureFlags.ResetCache(); }
    public void Dispose() { w.Dispose(); FeatureFlags.ResetCache(); }

    // Test-only: SQLite cannot SUM a decimal column in SQL, so the read-only totals below run with decimals mapped to double.
    private sealed class SumContext : Context
    {
        public SumContext(Microsoft.EntityFrameworkCore.DbContextOptions<Context> o) : base(o) { }
        protected override void OnModelCreating(Microsoft.EntityFrameworkCore.ModelBuilder mb)
        {
            base.OnModelCreating(mb);
            foreach (var p in mb.Model.GetEntityTypes().SelectMany(t => t.GetProperties())
                         .Where(p => p.ClrType == typeof(decimal) || p.ClrType == typeof(decimal?)))
                p.SetProviderClrType(typeof(double));
        }
    }
    private Context SumDb() => new SumContext(w.Db.Options);

    private sealed class Fx { public long Child, Mmr, HepA, MmrDose, HepADose, Invoice; }

    // MMR 1 (3,000) + Hepatitis A 1 (2,500) + visit fee 1,000 on one invoice of 6,500, collected by a PA.
    private Fx Seed(bool confirmed = true, decimal? hepA = 2500m, decimal? mmr = 3000m, decimal total = 6500m, decimal fee = 1000m, long? paId = 17, bool paid = true)
    {
        using var db = w.NewContext();
        var given = new DateTime(2023, 1, 11);
        var parent = new User { MobileNumber = "35" + Guid.NewGuid().ToString("N")[..8], Password = "x", UserType = "PARENT", CountryCode = "92" };
        db.Users.Add(parent); db.SaveChanges();
        var child = new Child { Name = "Test Child", ClinicId = w.ClinicA, UserId = parent.Id, DOB = new DateTime(2021, 12, 25) };
        db.Childs.Add(child); db.SaveChanges();
        var doses = new List<Dose>();
        foreach (var n in new[] { "MMR", "Hepatitis A" })
        {
            var v = new Vaccine { Name = n, Validity = 12 };
            db.Vaccines.Add(v); db.SaveChanges();
            var d = new Dose { Name = n + " 1", VaccineId = v.Id, DoseOrder = 1, MinAge = 0 };
            db.Doses.Add(d); db.SaveChanges(); doses.Add(d);
        }
        var inv = new InvoiceSubmission
        {
            ChildId = child.Id, DoctorId = w.DoctorId, PaId = paId, ClinicId = w.ClinicA, InvoiceDate = given, SubmittedAt = given,
            ConsultationFee = fee, TotalAmount = total, InvoiceStatus = "Active", PaymentMode = "Cash",
            IsConfirmedByDoctor = confirmed, ConfirmedAt = confirmed ? given : null, BankAmount = confirmed ? total : null
        };
        db.InvoiceSubmissions.Add(inv); db.SaveChanges();
        Schedule S(Dose d, decimal? amt) => new()
        {
            ChildId = child.Id, DoseId = d.Id, Date = new DateTime(2022, 12, 25), IsDone = true, GivenDate = given, DoneAt = given, Amount = amt,
            GivenByPaId = paId, PaymentCollectorPaId = paId, IsPaymentCollected = paid, InvoiceSubmissionId = inv.Id
        };
        var a = S(doses[0], mmr); var b = S(doses[1], hepA);
        db.Schedules.AddRange(a, b); db.SaveChanges();
        return new Fx { Child = child.Id, Mmr = a.Id, HepA = b.Id, MmrDose = doses[0].Id, HepADose = doses[1].Id, Invoice = inv.Id };
    }

    private Response<ScheduleDTO> Ungive(long scheduleId, Action<ScheduleDTO>? change = null)
    {
        using var db = w.NewContext();
        var dto = new ScheduleDTO { Id = scheduleId, IsDone = false };
        change?.Invoke(dto);
        return w.Schedules(db).Update(dto);
    }

    private T Read<T>(Func<Context, T> f) { using var db = w.NewContext(); return f(db); }
    private void Write(Action<Context> f) { using var db = w.NewContext(); f(db); db.SaveChanges(); }
    private InvoiceSubmission Inv(Fx f) => Read(db => db.InvoiceSubmissions.Single(i => i.Id == f.Invoice));
    private Schedule Sch(long id) => Read(db => db.Schedules.Single(s => s.Id == id));
    private JObject Trace(long scheduleId) => Read(db => db.PaActivityLogs.Where(l => l.ActionCode == DoctorUngive.LogCode).ToList()
        .Select(l => JObject.Parse(l.Notes)).Single(j => (long)j["scheduleId"]! == scheduleId));
    private long AddVisit(Fx f, long? invoiceId, bool closed, params long[] doses)
    {
        using var db = w.NewContext();
        var a = new PAAssignment { DoctorId = w.DoctorId, ClinicId = w.ClinicA, ChildId = f.Child, PersonalAssistantId = 17, AssignedAt = DateTime.UtcNow,
            InvoiceSubmissionId = invoiceId, IsCompleted = closed, IsCashConfirmedByDoctor = closed };
        db.PAAssignments.Add(a); db.SaveChanges();
        foreach (var d in doses) db.PAAssignmentSchedules.Add(new PAAssignmentSchedule { AssignmentId = a.Id, ScheduleId = d });
        db.SaveChanges();
        return a.Id;
    }
    private void Request(Fx f, long scheduleId, decimal amount) => Write(db => db.PaActivityLogs.Add(new PaActivityLog
    {
        DoctorId = w.DoctorId, PatientId = f.Child, ActionCode = UngiveReversalGuard.Code, IsReversal = true, ActionDate = DateTime.UtcNow,
        Notes = $"Amount pending reversal: {amount} | ScheduleId: {scheduleId} | InvoiceSubmissionId: {f.Invoice}"
    }));

    // ---- R1, R2: never blocked; the other dose keeps its invoice ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void One_of_two_doses_comes_off_the_invoice_and_the_other_stays_on_it(bool confirmed)
    {
        var f = Seed(confirmed);
        var r = Ungive(f.HepA);
        Assert.True(r.IsSuccess, r.Message);

        var hepA = Sch(f.HepA);
        Assert.False(hepA.IsDone); Assert.Null(hepA.InvoiceSubmissionId); Assert.Null(hepA.Amount); Assert.False(hepA.IsPaymentCollected);

        var inv = Inv(f);
        Assert.Equal(4000m, inv.TotalAmount);                 // 6,500 - 2,500
        Assert.Equal(1000m, inv.ConsultationFee);
        Assert.Equal("Active", inv.InvoiceStatus);
        Assert.Equal(confirmed, inv.IsConfirmedByDoctor);
        Assert.Equal(confirmed ? new DateTime(2023, 1, 11) : (DateTime?)null, inv.ConfirmedAt);

        var mmr = Sch(f.Mmr);
        Assert.True(mmr.IsDone); Assert.Equal(f.Invoice, mmr.InvoiceSubmissionId); Assert.Equal(3000m, mmr.Amount); Assert.True(mmr.IsPaymentCollected);

        var t = Trace(f.HepA);
        Assert.Equal(6500m, (decimal)t["oldTotal"]!); Assert.Equal(4000m, (decimal)t["newTotal"]!);
        Assert.Equal(confirmed, (bool)t["wasConfirmed"]!); Assert.False((bool)t["cancelled"]!);
        var am = Read(db => db.InvoiceAmendments.Single(x => x.InvoiceSubmissionId == f.Invoice));
        Assert.True(am.IsApprovedByDoctor); Assert.Equal(6500m, am.OldAmount); Assert.Equal(4000m, am.NewAmount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]       // the PA on an old invoice was deleted since: the ungive must still work
    public void The_record_names_the_PA_only_while_the_PA_exists(bool exists)
    {
        long pa = 999;
        if (exists) Write(db =>
        {
            var u = new User { MobileNumber = "3922222222", Password = "x", UserType = "PA", CountryCode = "92" };
            db.Users.Add(u); db.SaveChanges();
            var p = new PersonalAssistant { Name = "Real PA", DoctorId = w.DoctorId, UserId = u.Id, IsActive = true };
            db.PersonalAssistant.Add(p); db.SaveChanges(); pa = p.Id;
        });
        var f = Seed(paId: pa);
        Assert.True(Ungive(f.HepA).IsSuccess);
        var log = Read(db => db.PaActivityLogs.Single(l => l.ActionCode == DoctorUngive.LogCode));
        Assert.Equal(exists ? pa : (long?)null, log.PaId);
        Assert.Equal(w.DoctorId, log.DoctorId); Assert.Equal(f.Child, log.PatientId); Assert.False(log.IsReversal);
        Assert.Equal(pa, (long)Trace(f.HepA)["paId"]!);
    }

    // ---- R4: last dose ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_last_dose_cancels_the_invoice_and_keeps_it(bool confirmed)
    {
        var f = Seed(confirmed);
        Assert.True(Ungive(f.HepA).IsSuccess);
        Assert.True(Ungive(f.Mmr).IsSuccess);
        var inv = Inv(f);
        Assert.Equal("Cancelled", inv.InvoiceStatus);
        Assert.Equal(4000m, inv.TotalAmount);                 // what was on it when it was cancelled
        Assert.Equal(confirmed, inv.IsConfirmedByDoctor);
        Assert.Equal(confirmed ? 6500m : (decimal?)null, inv.BankAmount);
        Assert.False(Read(db => db.Schedules.Any(s => s.InvoiceSubmissionId == f.Invoice)));
        Assert.True((bool)Trace(f.Mmr)["cancelled"]!);
        Assert.Equal(0m, (decimal)Trace(f.Mmr)["newTotal"]!);
    }

    [Fact]
    public void After_a_cancel_the_dose_can_be_given_and_invoiced_again_on_a_new_invoice()
    {
        var f = Seed();
        Ungive(f.HepA); Ungive(f.Mmr);
        Write(db => { var s = db.Schedules.Single(x => x.Id == f.HepA); s.IsDone = true; s.GivenDate = new DateTime(2023, 1, 11); });
        using (var db = w.NewContext())
            Assert.True(w.Schedules(db).updateInvoice(new BulkInvoiceSubmitDTO { ChildId = f.Child, DoctorId = w.DoctorId, ClinicId = w.ClinicA,
                InvoiceDate = new DateTime(2023, 1, 11), ConsultationFee = 0, Schedules = new() { new() { Id = f.HepA, Amount = 2000 } } }).IsSuccess);
        var all = Read(db => db.InvoiceSubmissions.Where(i => i.ChildId == f.Child).OrderBy(i => i.Id).ToList());
        Assert.Equal(2, all.Count);
        Assert.Equal("Cancelled", all[0].InvoiceStatus); Assert.Equal(4000m, all[0].TotalAmount);
        Assert.Equal(2000m, all[1].TotalAmount); Assert.False(all[1].IsConfirmedByDoctor);
        Assert.Equal(all[1].Id, Sch(f.HepA).InvoiceSubmissionId);
    }

    // ---- R3 and the fee floor ----

    [Fact]
    public void An_old_dose_without_an_amount_leaves_the_total_and_says_so()
    {
        var f = Seed(hepA: null, mmr: null, total: 3221m, fee: 0m);
        Assert.True(Ungive(f.HepA).IsSuccess);
        Assert.Equal(3221m, Inv(f).TotalAmount);
        Assert.Equal("Active", Inv(f).InvoiceStatus);
        Assert.False((bool)Trace(f.HepA)["amountKnown"]!);
        Assert.False(Read(db => db.InvoiceAmendments.Any()));   // nothing changed, so no "Edited" row
    }

    [Fact]
    public void The_total_never_drops_below_the_visit_fee()
    {
        var f = Seed(hepA: 9000m);
        Ungive(f.HepA);
        Assert.Equal(1000m, Inv(f).TotalAmount);
    }

    [Fact]
    public void A_total_already_below_the_fee_is_not_raised()
    {
        var f = Seed(total: 500m);
        Ungive(f.HepA);
        Assert.Equal(500m, Inv(f).TotalAmount);
    }

    // ---- R7: the PA ----

    [Theory]
    [InlineData(true, 0)]        // confirmed: owed nothing before, owes nothing after
    [InlineData(false, 4000)]    // unconfirmed: owes only what is left on the invoice
    public void The_PA_owes_nothing_for_the_ungiven_dose(bool confirmed, int owes)
    {
        var f = Seed(confirmed);
        Ungive(f.HepA);
        decimal Pending() { using var db = SumDb(); return (decimal)Result.Prop(new PaCashHandoverController(db).GetMyReconciliation(17), "ResponseData", "TotalPending")!; }
        Assert.Equal(owes, Pending());
        Assert.False(Read(db => db.PaPayableAdjustments.Any()));
        Ungive(f.Mmr);
        Assert.Equal(0m, Pending());
    }

    // ---- R5: an undecided PA request ----

    [Fact]
    public void An_undecided_PA_request_keeps_the_invoice_until_the_doctor_decides()
    {
        var f = Seed(confirmed: false);
        Write(db => { var s = db.Schedules.Single(x => x.Id == f.HepA); s.IsDone = false; s.InvoiceSubmissionId = null; s.Amount = null; s.IsPaymentCollected = false; });
        Request(f, f.HepA, 2500m);
        Assert.True(Ungive(f.Mmr).IsSuccess);
        Assert.Equal("Active", Inv(f).InvoiceStatus);
        Assert.Equal(3500m, Inv(f).TotalAmount);              // 2,500 still undecided + 1,000 fee
    }

    [Fact]
    public void A_stale_request_for_the_same_dose_cannot_take_the_money_off_twice()
    {
        var f = Seed(confirmed: false);
        Request(f, f.HepA, 2500m);                            // PA ungave, gave again (linked again), request still open
        Assert.True(Ungive(f.HepA).IsSuccess);
        Assert.Equal(4000m, Inv(f).TotalAmount);
        var log = Read(db => db.PaActivityLogs.Single(l => l.ActionCode == UngiveReversalGuard.Code));
        Assert.True(log.IsReversalApproved);
        using (var db = w.NewContext()) Assert.False(Result.Of(new PaActivityLogController(db).ApproveReversal(log.Id)).IsSuccess);
        Assert.Equal(4000m, Inv(f).TotalAmount);
        Assert.False(Read(db => db.PaPayableAdjustments.Any()));
    }

    [Fact]
    public void Approving_a_request_on_a_cancelled_invoice_moves_no_money_and_keeps_the_invoice()
    {
        var f = Seed(confirmed: false, total: 2500m, fee: 0m);
        Write(db => { db.Schedules.Single(x => x.Id == f.HepA).IsDone = false; db.InvoiceSubmissions.Single(i => i.Id == f.Invoice).InvoiceStatus = "Cancelled"; });
        Request(f, f.HepA, 2500m);
        var id = Read(db => db.PaActivityLogs.Single(l => l.ActionCode == UngiveReversalGuard.Code).Id);
        using (var db = w.NewContext()) Assert.True(Result.Of(new PaActivityLogController(db).ApproveReversal(id)).IsSuccess);
        Assert.Equal(2500m, Inv(f).TotalAmount);
        Assert.False(Read(db => db.PaPayableAdjustments.Any()));
    }

    // ---- R9: pending PA edit ----

    [Fact]
    public void A_pending_PA_edit_drops_with_the_invoice_and_is_rejected_when_it_is_cancelled()
    {
        var f = Seed(confirmed: false);
        Write(db =>
        {
            db.InvoiceAmendments.Add(new InvoiceAmendment { InvoiceSubmissionId = f.Invoice, AmendmentType = "Edit", OldAmount = 6500, NewAmount = 7000, DoctorId = w.DoctorId });
            db.InvoiceSubmissions.Single(i => i.Id == f.Invoice).HasPendingAmendment = true;
        });
        Ungive(f.HepA);
        var am = Read(db => db.InvoiceAmendments.Single(a => !a.IsApprovedByDoctor));
        Assert.Equal(4500m, am.NewAmount); Assert.Equal(4000m, am.OldAmount); Assert.False(am.IsRejectedByDoctor);
        Ungive(f.Mmr);
        Assert.True(Read(db => db.InvoiceAmendments.Single(a => a.Id == am.Id)).IsRejectedByDoctor);
        Assert.False(Inv(f).HasPendingAmendment);
    }

    // ---- R10: the visit ----

    [Fact]
    public void An_emptied_visit_closes_and_the_other_visit_keeps_the_shared_invoice()
    {
        var f = Seed(confirmed: false, paid: false);
        var hepVisit = AddVisit(f, f.Invoice, false, f.HepA);
        var mmrVisit = AddVisit(f, f.Invoice, false, f.Mmr);
        Assert.True(Ungive(f.HepA).IsSuccess);
        Assert.False(Read(db => db.PAAssignments.Any(a => a.Id == hepVisit)));                                   // closed as before
        Assert.Equal(f.Invoice, Read(db => db.PAAssignments.Single(a => a.Id == mmrVisit).InvoiceSubmissionId)); // untouched
    }

    [Fact]
    public void A_visit_with_another_given_dose_stays_open_and_keeps_its_invoice()
    {
        var f = Seed(confirmed: false);
        var visit = AddVisit(f, f.Invoice, false, f.HepA, f.Mmr);
        Ungive(f.HepA);
        Assert.Equal(f.Invoice, Read(db => db.PAAssignments.Single(a => a.Id == visit).InvoiceSubmissionId));
        Ungive(f.Mmr);
        Assert.False(Read(db => db.PAAssignments.Any(a => a.Id == visit)));
    }

    [Fact]
    public void A_confirmed_visit_stays_closed()
    {
        var f = Seed();
        var visit = AddVisit(f, f.Invoice, true, f.HepA, f.Mmr);
        Ungive(f.HepA); Ungive(f.Mmr);
        Assert.True(Read(db => db.PAAssignments.Single(a => a.Id == visit)).IsCashConfirmedByDoctor);
    }

    // ---- R8: the printed invoice ----

    private void Print(Fx f, string number, params long[] doseIds) => Write(db =>
    {
        foreach (var d in doseIds) db.Invoices.Add(new Invoice { InvoiceId = number, DoseId = d, ChildId = f.Child, DoctorId = w.DoctorId, ClinicId = w.ClinicA, Amount = 100 });
    });
    private bool Cancelled(string number)
    {
        using var db = SumDb();
        var r = new ChildController(db, null!, null!, new ConfigurationBuilder().Build()).VerifyInvoice(number);
        return (string)Result.Prop(r, "Status")! == "Cancelled";
    }

    [Fact]
    public void The_QR_code_says_cancelled_after_a_doctor_ungive_that_sends_no_doctor_id()
    {
        var f = Seed();
        Print(f, "23000100", f.MmrDose, f.HepADose);
        Print(f, "23000101", f.MmrDose + 1000);               // another number of the same child
        Assert.False(Cancelled("23000100"));
        Ungive(f.HepA);
        Assert.True(Cancelled("23000100"));
        Assert.All(Read(db => db.Invoices.Where(i => i.InvoiceId == "23000100").ToList()), i => Assert.True(i.IsVoided));   // the parent cannot open the old PDF from MMR either
        Assert.False(Cancelled("23000101"));
    }

    [Theory]
    [InlineData("25000007", true, false)]     // last year's paper, this year's was never printed: left alone
    [InlineData("26000007", true, true)]      // this year's paper
    [InlineData("26000007", false, false)]    // this year's dose was never invoiced: the paper is not its own
    public void A_repeating_dose_never_cancels_an_earlier_years_paper(string number, bool invoiced, bool cancelled)
    {
        var f = Seed();
        var id = Read(db => db.Schedules.Single(s => s.Id == f.HepA).DoseId);
        long now = 0;
        Write(db =>
        {
            var s = new Schedule { ChildId = f.Child, DoseId = id, Date = new DateTime(2026, 10, 1), IsDone = true, GivenDate = new DateTime(2026, 10, 1), Amount = 500 };
            db.Schedules.Add(s); db.SaveChanges(); now = s.Id;
            if (!invoiced) return;
            var inv = new InvoiceSubmission { ChildId = f.Child, DoctorId = w.DoctorId, InvoiceDate = s.GivenDate.Value, SubmittedAt = s.GivenDate.Value, TotalAmount = 500 };
            db.InvoiceSubmissions.Add(inv); db.SaveChanges(); s.InvoiceSubmissionId = inv.Id;
        });
        Print(f, number, id);
        Assert.True(Ungive(now).IsSuccess);
        Assert.Equal(cancelled, Cancelled(number));
        Assert.Equal(6500m, Inv(f).TotalAmount);               // the 2023 invoice is not touched
    }

    // ---- bulk ----

    [Fact]
    public void Bulk_ungive_by_the_doctor_cancels_once_clears_the_payment_and_closes_the_visit()
    {
        var f = Seed();
        Write(db => db.InvoiceSubmissions.Single(i => i.Id == f.Invoice).IsConfirmedByDoctor = false);
        var visit = AddVisit(f, f.Invoice, false, f.HepA, f.Mmr);
        Print(f, "23000200", f.MmrDose, f.HepADose);
        using (var db = w.NewContext())
        {
            var r = w.Schedules(db).UpdateBulkInjection(new ScheduleDTO { Id = f.Mmr, IsDone = false, Date = new DateTime(2022, 12, 25) });
            Assert.True(r.IsSuccess, r.Message);
        }
        Assert.Equal("Cancelled", Inv(f).InvoiceStatus);
        foreach (var id in new[] { f.Mmr, f.HepA })
        { var s = Sch(id); Assert.False(s.IsDone); Assert.False(s.IsPaymentCollected); Assert.Null(s.InvoiceSubmissionId); }
        Assert.Equal(2, Read(db => db.PaActivityLogs.Count(l => l.ActionCode == DoctorUngive.LogCode)));
        Assert.True(Cancelled("23000200"));
        Assert.False(Read(db => db.PAAssignments.Any(a => a.Id == visit)));
    }

    // ---- managers ----

    [Fact]
    public void A_manager_ungive_asks_the_doctor_and_leaves_the_invoice()
    {
        var f = Seed(confirmed: false);
        long mgr = 0, uid = 0; var stamp = "";
        Write(db =>
        {
            var u = new User { MobileNumber = "3911111111", Password = "x", UserType = "MANAGER", CountryCode = "92" };
            db.Users.Add(u); db.SaveChanges();
            var m = new Manager { Name = "Mgr", DoctorId = w.DoctorId, UserId = u.Id, IsActive = true };
            db.Manager.Add(m); db.SaveChanges();
            db.ManagerPermissions.Add(new ManagerPermission { ManagerId = m.Id, CanGiveVaccine = true });
            db.ManagerAccess.Add(new ManagerAccess { ManagerId = m.Id, ClinicId = w.ClinicA });
            var s = db.Schedules.Single(x => x.Id == f.HepA); s.GivenByPaId = null; s.GivenByManagerId = m.Id; s.DoneAt = DateTime.UtcNow;
            mgr = m.Id; uid = u.Id; stamp = u.SecurityStamp;
        });
        AddVisit(f, f.Invoice, false, f.HepA, f.Mmr);
        var r = Ungive(f.HepA, d => { d.ManagerId = mgr; d.CallerUserId = uid; d.SecurityStamp = stamp; });
        Assert.True(r.IsSuccess, r.Message);
        Assert.Equal(6500m, Inv(f).TotalAmount);
        var log = Read(db => db.PaActivityLogs.Single(l => l.ActionCode == UngiveReversalGuard.Code));
        Assert.Equal(mgr, log.ManagerId); Assert.Equal(w.DoctorId, log.DoctorId); Assert.True(log.IsReversal);
        Assert.Equal((f.HepA, f.Invoice), UngiveReversalGuard.ParseNotes(log.Notes));
        Assert.Equal(2500m, UngiveReversalGuard.ParseAmount(log.Notes));
        Assert.False(Read(db => db.PaActivityLogs.Any(l => l.ActionCode == DoctorUngive.LogCode)));
    }

    // ---- because the invoice is kept ----

    [Fact]
    public void A_cancelled_invoice_cannot_be_confirmed_from_a_stale_screen()
    {
        var f = Seed(confirmed: false);
        Ungive(f.HepA); Ungive(f.Mmr);
        using (var db = w.NewContext())
        {
            var u = db.Users.Single(x => x.Id == db.Doctors.Single(d => d.Id == w.DoctorId).UserId);
            var r = Result.Of(w.Schedules(db).ConfirmInvoice(f.Invoice, w.DoctorId, u.Id, u.SecurityStamp));
            Assert.False(r.IsSuccess); Assert.Contains("cancelled", r.Message);
        }
        Assert.False(Inv(f).IsConfirmedByDoctor);
    }

    [Fact]
    public void Dashboard_and_sales_summary_do_not_count_the_fee_of_a_cancelled_invoice()
    {
        var f = Seed();
        var day = new DateTime(2023, 1, 11);
        Write(db => db.Schedules.Single(s => s.Id == f.Mmr).BrandId = w.BrandId);
        (decimal Board, decimal Sales) Fees()
        {
            using var db = SumDb();
            var b = new DashboardController(db).GetAdvanced(w.DoctorId, 0, day, day).GetAwaiter().GetResult();
            var s = new StockController(db, new InventoryTransactionService(db)).GetSalesSummary(w.ClinicA, w.DoctorId, day, day).GetAwaiter().GetResult();
            var board = JObject.FromObject(Assert.IsType<OkObjectResult>(b).Value!).SelectTokens("$..Revenue").First().Value<decimal>();
            return (board, (decimal)Result.Prop(s, "ResponseData", "TotalVaxFee")!);
        }
        Assert.Equal((6500m, 1000m), Fees());
        Write(db => db.InvoiceSubmissions.Single(i => i.Id == f.Invoice).InvoiceStatus = "Cancelled");
        Assert.Equal((5500m, 0m), Fees());                    // the doses are still given in this set-up; only the fee goes
    }

    // ---- stock ----

    [Fact]
    public void A_stock_dose_on_a_confirmed_invoice_goes_back_to_its_batch_once()
    {
        w.PostBill(w.ClinicA, 5, 100);
        int Stock() => Read(db => db.Stocks.Where(s => s.BrandId == w.BrandId && s.ClinicId == w.ClinicA).Sum(s => (int)s.Quantity));
        var before = Stock();
        using (var db = w.NewContext())
            Assert.True(w.Schedules(db).Update(new ScheduleDTO { Id = w.Schedule1Id, ChildId = w.ChildId, DoseId = (int)w.Dose1Id, DoctorId = w.DoctorId, IsDone = true,
                GivenDate = StockWorld.Today, BrandId = w.BrandId, Date = StockWorld.Today, IsPAApprove = true }).IsSuccess);
        Assert.Equal(before - 1, Stock());
        using (var db = w.NewContext())
            Assert.True(w.Schedules(db).updateInvoice(new BulkInvoiceSubmitDTO { ChildId = w.ChildId, DoctorId = w.DoctorId, ClinicId = w.ClinicA, InvoiceDate = StockWorld.Today,
                ConsultationFee = 500, Schedules = new() { new() { Id = w.Schedule1Id, Amount = 1500 } } }).IsSuccess);
        Write(db => db.InvoiceSubmissions.Single().IsConfirmedByDoctor = true);
        var r = Ungive(w.Schedule1Id);
        Assert.True(r.IsSuccess, r.Message);
        Assert.Equal(before, Stock());
        Assert.True(Ungive(w.Schedule1Id).IsSuccess);         // a second tap changes nothing
        Assert.Equal(before, Stock());
        Assert.Equal("Cancelled", Read(db => db.InvoiceSubmissions.Single().InvoiceStatus));
        Assert.Equal(1, Read(db => db.PaActivityLogs.Count(l => l.ActionCode == DoctorUngive.LogCode)));
    }

    [Fact]
    public void A_dose_from_before_the_stock_period_asks_once_changes_nothing_then_ungives_without_stock()
    {
        var f = Seed();
        Write(db => { db.Clinics.Find(w.ClinicA)!.StockPeriodStart = new DateTime(2026, 7, 6); db.Schedules.Single(s => s.Id == f.HepA).BrandId = w.BrandId; });
        var moves = Read(db => db.InventoryTransactions.Where(t => t.QuantityDelta != 0).Count());
        var ask = Ungive(f.HepA);
        Assert.True(ask.IsWarning);
        Assert.Equal(6500m, Inv(f).TotalAmount); Assert.True(Sch(f.HepA).IsDone);
        Assert.False(Read(db => db.PaActivityLogs.Any()));
        var r = Ungive(f.HepA, d => d.ConfirmPreResetUngive = true);
        Assert.True(r.IsSuccess, r.Message);
        Assert.Equal(4000m, Inv(f).TotalAmount); Assert.False(Sch(f.HepA).IsDone);
        Assert.Equal(moves, Read(db => db.InventoryTransactions.Where(t => t.QuantityDelta != 0).Count()));
    }

    // ---- a later dose still blocks; one at a time per child ----

    [Fact]
    public void A_later_given_dose_still_has_to_be_ungiven_first()
    {
        Write(db => { foreach (var s in db.Schedules.Where(s => s.ChildId == w.ChildId)) { s.IsDone = true; s.GivenDate = StockWorld.Today; } });
        var r = Ungive(w.Schedule1Id);
        Assert.False(r.IsSuccess); Assert.Contains("Ungive it first", r.Message);
    }

    [Fact]
    public async Task Two_ungives_of_one_child_wait_for_each_other()
    {
        var f = Seed();
        Task<Response<ScheduleDTO>> second;
        using (var taken = new ManualResetEventSlim())
        using (var release = new ManualResetEventSlim())
        {
            var first = Task.Run(() => { lock (DoctorUngive.LockFor(f.Child)) { taken.Set(); release.Wait(); } });
            taken.Wait();
            second = Task.Run(() => Ungive(f.HepA));
            await Task.Delay(400);
            Assert.False(second.IsCompleted);
            release.Set();
            await first;
        }
        Assert.True((await second).IsSuccess);
        Assert.Equal(4000m, Inv(f).TotalAmount);
    }
}
