using Microsoft.AspNetCore.Http;
using VaccineAPI.ModelDTO;
using VaccineAPI.Models;
using VaccineAPI.Services;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases;

/// <summary>INVOICE_FLOW_SPEC.md 4a (charge fee only for today, unless the doctor) and 4b (void invoice).</summary>
[Collection("AuthStatics")]
public class InvoiceRulesTests : IDisposable
{
    private readonly IHttpContextAccessor? _saved = AuthContext.Accessor;
    private readonly StockWorld w = new();
    public void Dispose() { AuthContext.Accessor = _saved; w.Dispose(); }

    private void As(string? role, long? doctorId = null)
    {
        var http = new DefaultHttpContext();
        if (role != null) http.Items["auth.identity"] = new AuthIdentity { UserId = 1, Role = role, DoctorId = doctorId ?? w.DoctorId, PaId = role == "PA" ? 19 : null, ManagerId = role == "MANAGER" ? 5 : null };
        AuthContext.Accessor = new HttpContextAccessor { HttpContext = http };
    }

    private void Give(DateTime given, long? brandId, bool disease = false)
    {
        using var db = w.NewContext();
        foreach (var s in db.Schedules.Where(s => s.ChildId == w.ChildId).ToList())
        { s.IsDone = true; s.GivenDate = given; s.BrandId = brandId; if (disease) s.IsDisease = true; }
        db.SaveChanges();
    }

    private Response<object> Save(DateTime day, long? paId = null, long? managerId = null, decimal amount = 0, decimal fee = 1000)
    {
        using var db = w.NewContext();
        return w.Schedules(db).updateInvoice(new BulkInvoiceSubmitDTO
        {
            ChildId = w.ChildId, DoctorId = w.DoctorId, ClinicId = w.ClinicA, PaId = paId, ManagerId = managerId, InvoiceDate = day, ConsultationFee = fee,
            Schedules = new List<ScheduleAmountItem> { new() { Id = w.Schedule1Id, Amount = amount }, new() { Id = w.Schedule2Id, Amount = amount } }
        });
    }

    private Response<object> VoidIt(params long[] ids)
    {
        using var db = w.NewContext();
        return w.Schedules(db).VoidInvoice(new VoidInvoiceDTO { DoctorId = w.DoctorId, ChildId = w.ChildId, ScheduleIds = ids.Length > 0 ? ids.ToList() : new List<long> { w.Schedule1Id } });
    }

    [Theory]
    [InlineData("PA", 0, true)]
    [InlineData("PA", -1, false)]
    [InlineData("MANAGER", 0, true)]
    [InlineData("MANAGER", -1, false)]
    [InlineData("DOCTOR", -1, true)]
    [InlineData("DOCTOR", -400, true)]
    public void Charge_fee_follows_the_given_date(string role, int days, bool ok)
    {
        var day = StockWorld.Today.AddDays(days);
        Give(day, null); As(role);
        var r = Save(day, role == "PA" ? 19 : null, role == "MANAGER" ? 5 : null);
        Assert.Equal(ok, r.IsSuccess);
        if (!ok) Assert.Equal(InvoiceRules.FeePastDateMsg, r.Message);
        using var db = w.NewContext();
        Assert.Equal(ok ? 1 : 0, db.InvoiceSubmissions.Count());
    }

    [Fact]
    public void An_old_app_without_a_token_is_held_to_the_rule_by_its_pa_id()
    {
        Give(StockWorld.Today.AddDays(-3), null); As(null);
        Assert.False(Save(StockWorld.Today.AddDays(-3), paId: 19).IsSuccess);
    }

    [Fact]
    public void A_past_clinic_stock_visit_can_still_be_invoiced_by_a_pa()
    {
        Give(StockWorld.Today.AddDays(-3), w.BrandId); As("PA");
        Assert.True(Save(StockWorld.Today.AddDays(-3), paId: 19, amount: 500).IsSuccess);
    }

    [Fact]
    public void Void_returns_the_visit_to_no_invoice_and_it_can_be_invoiced_again()
    {
        Give(StockWorld.Today, w.BrandId); As("DOCTOR");
        Assert.True(Save(StockWorld.Today, amount: 500).IsSuccess);
        using (var db = w.NewContext())
        {
            db.Invoices.Add(new Invoice { InvoiceId = "26000001", DoseId = w.Dose1Id, ChildId = w.ChildId, DoctorId = w.DoctorId, ClinicId = w.ClinicA });
            db.SaveChanges();
        }
        var r = VoidIt();
        Assert.True(r.IsSuccess, r.Message);
        using (var db = w.NewContext())
        {
            Assert.Equal("Cancelled", db.InvoiceSubmissions.Single().InvoiceStatus);
            Assert.True(db.Invoices.Single().IsVoided);
            Assert.All(db.Schedules.Where(s => s.ChildId == w.ChildId).ToList(), s =>
            { Assert.True(s.IsDone); Assert.Null(s.InvoiceSubmissionId); Assert.Null(s.Amount); Assert.Equal(w.BrandId, s.BrandId); });
            Assert.Equal(1, db.PaActivityLogs.Count(l => l.ActionCode == "InvoiceVoided"));
        }
        using (var db = w.NewContext())
            Assert.Contains("isSubmitted = False", ((Microsoft.AspNetCore.Mvc.OkObjectResult)w.Schedules(db).GetInvoiceStatus(w.ChildId, w.DoctorId, StockWorld.Today)).Value!.ToString());
        Assert.False(VoidIt().IsSuccess);
        Assert.True(Save(StockWorld.Today, amount: 700).IsSuccess);
        using var fin = w.NewContext();
        Assert.Equal(2, fin.InvoiceSubmissions.Count());
        Assert.Equal(1, fin.InvoiceSubmissions.Count(i => i.InvoiceStatus == "Active" && i.EditCount == 0));
    }

    [Theory]
    [InlineData("PA")]
    [InlineData("MANAGER")]
    [InlineData("PARENT")]
    [InlineData(null)]
    [InlineData("OTHERDOCTOR")]
    public void Only_the_invoices_own_signed_in_doctor_can_void(string? role)
    {
        Give(StockWorld.Today, w.BrandId); As("DOCTOR");
        Assert.True(Save(StockWorld.Today, amount: 500).IsSuccess);
        if (role == "OTHERDOCTOR") As("DOCTOR", 999); else As(role);
        Assert.False(VoidIt().IsSuccess);
        using var db = w.NewContext();
        Assert.Equal("Active", db.InvoiceSubmissions.Single().InvoiceStatus);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_paid_or_confirmed_invoice_is_never_voided(bool paid)
    {
        Give(StockWorld.Today, w.BrandId); As("DOCTOR");
        Assert.True(Save(StockWorld.Today, amount: 500).IsSuccess);
        using (var db = w.NewContext())
        {
            if (paid) db.Schedules.Single(s => s.Id == w.Schedule2Id).IsPaymentCollected = true;   // the other dose of the visit
            else db.InvoiceSubmissions.Single().IsConfirmedByDoctor = true;
            db.SaveChanges();
        }
        Assert.False(VoidIt().IsSuccess);
        using var after = w.NewContext();
        Assert.Equal("Active", after.InvoiceSubmissions.Single().InvoiceStatus);
        Assert.Equal(2, after.Schedules.Count(s => s.InvoiceSubmissionId != null));
    }

    [Fact]
    public void Voiding_a_pa_invoice_frees_the_assignment_and_tells_the_pa()
    {
        long pa;
        using (var db = w.NewContext())
        {
            var p = new PersonalAssistant { Name = "PA", DoctorId = w.DoctorId, UserId = db.Users.First().Id };
            db.PersonalAssistant.Add(p); db.SaveChanges(); pa = p.Id;
        }
        Give(StockWorld.Today, w.BrandId); As("PA");
        Assert.True(Save(StockWorld.Today, paId: pa, amount: 500).IsSuccess);
        using (var db = w.NewContext())
        {
            db.PAAssignments.Add(new PAAssignment { ChildId = w.ChildId, DoctorId = w.DoctorId, ClinicId = w.ClinicA, PersonalAssistantId = pa, InvoiceSubmissionId = db.InvoiceSubmissions.Single().Id });
            db.SaveChanges();
        }
        As("DOCTOR");
        var r = VoidIt();
        Assert.True(r.IsSuccess, r.Message);
        using var fin = w.NewContext();
        Assert.All(fin.PAAssignments.ToList(), a => { Assert.Null(a.InvoiceSubmissionId); Assert.False(a.IsCancelled); });
        Assert.Equal(1, fin.Notifications.Count(n => n.Type == "InvoiceVoided" && n.RecipientId == pa));
    }

    [Fact]
    public void The_saved_fee_comes_from_the_visits_own_invoice_not_another_one_of_that_day()
    {
        long mine, other;
        using (var db = w.NewContext())
        {
            var a = new InvoiceSubmission { ChildId = w.ChildId, DoctorId = w.DoctorId, ClinicId = w.ClinicA, InvoiceDate = StockWorld.Today, ConsultationFee = 1800, InvoiceStatus = "Active" };
            var b = new InvoiceSubmission { ChildId = w.ChildId, DoctorId = w.DoctorId, ClinicId = w.ClinicA, InvoiceDate = StockWorld.Today, ConsultationFee = 0, InvoiceStatus = "Active" };
            db.InvoiceSubmissions.Add(a); db.SaveChanges(); db.InvoiceSubmissions.Add(b); db.SaveChanges(); mine = a.Id; other = b.Id;
        }
        decimal Fee(long? id)
        {
            using var db = w.NewContext();
            var c = new VaccineAPI.Controllers.ChildController(db, null!, null!, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
            var ok = (Microsoft.AspNetCore.Mvc.OkObjectResult)c.GetConsultationFeeForVisit(w.ChildId, StockWorld.Today.ToString("yyyy-MM-dd"), id).Result!;
            return ((Response<decimal>)ok.Value!).ResponseData;
        }
        Assert.Equal(1800, Fee(mine));
        Assert.Equal(0, Fee(other));
        Assert.Equal(0, Fee(null)); // old apps: newest of the day, as before
        // The other visit of that day has used its one edit; this one has not, and must not be locked by it.
        using (var db = w.NewContext())
        {
            db.InvoiceSubmissions.Single(x => x.Id == mine).EditCount = 1;
            foreach (var x in db.InvoiceSubmissions) x.SubmittedAt = DateTime.UtcNow;
            db.SaveChanges();
        }
        string Status(long id)
        {
            using var db = w.NewContext();
            return ((Microsoft.AspNetCore.Mvc.OkObjectResult)w.Schedules(db).GetInvoiceStatus(w.ChildId, w.DoctorId, StockWorld.Today, id)).Value!.ToString()!;
        }
        Assert.Contains("canEdit = False", Status(mine));
        Assert.Contains("canEdit = True", Status(other));
    }

    [Fact]
    public void The_invoice_page_is_told_which_visit_has_an_invoice()
    {
        Give(StockWorld.Today, w.BrandId); As("DOCTOR");
        List<ScheduleDTO> Page()
        {
            using var db = w.NewContext();
            var due = db.Schedules.Single(s => s.Id == w.Schedule1Id).Date;
            return w.Schedules(db).GetVaccineBrands(new ScheduleDTO { ChildId = w.ChildId, Date = due }).ResponseData;
        }
        Assert.All(Page(), d => Assert.Null(d.InvoiceSubmissionId));
        Assert.True(Save(StockWorld.Today, amount: 500).IsSuccess);
        using var after = w.NewContext();
        var id = after.InvoiceSubmissions.Single().Id;
        Assert.Contains(Page(), d => d.Id == w.Schedule1Id && d.InvoiceSubmissionId == id);
    }
}
