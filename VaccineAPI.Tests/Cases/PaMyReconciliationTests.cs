using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using VaccineAPI.Controllers;
using VaccineAPI.Models;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases;

/// <summary>
/// PA_ORPHAN_INVOICE_FIX_SPEC.md acceptance A1-A5 for PaCashHandoverController.GetMyReconciliation.
/// </summary>
public class PaMyReconciliationTests
{
    // Test-only harness: SQLite cannot SUM a decimal column server-side (the controller sums
    // PaPayableAdjustments.Amount in SQL). Map that one column to double for SQLite only.
    private sealed class SqliteSumContext : Context
    {
        public SqliteSumContext(Microsoft.EntityFrameworkCore.DbContextOptions<Context> o) : base(o) { }
        protected override void OnModelCreating(Microsoft.EntityFrameworkCore.ModelBuilder mb)
        {
            base.OnModelCreating(mb);
            mb.Entity<PaPayableAdjustment>().Property(a => a.Amount).HasConversion<double>();
        }
    }

    private static long SeedPa(StockWorld w)
    {
        using var db = w.NewContext();
        var u = new User { MobileNumber = "33" + Guid.NewGuid().ToString("N")[..8], Password = "x", UserType = "PA", CountryCode = "92" };
        db.Users.Add(u); db.SaveChanges();
        var pa = new PersonalAssistant { Name = "Omar", DoctorId = w.DoctorId, UserId = u.Id, IsActive = true };
        db.PersonalAssistant.Add(pa); db.SaveChanges();
        return pa.Id;
    }

    private static long Inv(StockWorld w, long paId, decimal amt, string status = "Active", bool confirmed = false,
        bool pendingHandover = false, DateTime? doneAt = null, string? mode = null, long? clinic = null)
    {
        using var db = w.NewContext();
        var i = new InvoiceSubmission
        {
            ChildId = w.ChildId, DoctorId = w.DoctorId, PaId = paId, ClinicId = clinic ?? w.ClinicA,
            InvoiceDate = DateTime.UtcNow, SubmittedAt = DateTime.UtcNow, TotalAmount = amt,
            InvoiceStatus = status, IsConfirmedByDoctor = confirmed, PendingHandover = pendingHandover,
            HandoverDoneAt = doneAt, PaymentMode = mode
        };
        db.InvoiceSubmissions.Add(i); db.SaveChanges();
        return i.Id;
    }

    private static void DirectSaleCash(StockWorld w, long paId, decimal amt, string bill)
    {
        using var db = w.NewContext();
        db.BypassInventoryWriterCheck = true;
        db.DirectSales.Add(new DirectSale
        {
            BrandId = w.BrandId, ClinicId = w.ClinicA, DoctorId = w.DoctorId, Quantity = 1,
            SalePricePerUnit = amt, TotalSaleValue = amt, PaymentMode = "Cash", IsPaymentApproved = true,
            IsPaymentCollected = true, PaymentCollectorPaId = paId, SaleBillNo = bill, SaleDate = DateTime.UtcNow,
            ClientName = "Walk-in"
        });
        db.SaveChanges();
    }

    private static JToken Call(StockWorld w, long paId, long? clinicId = null)
    {
        using var db = new SqliteSumContext(w.Db.Options);
        var res = (OkObjectResult)new PaCashHandoverController(db).GetMyReconciliation(paId, clinicId);
        return JObject.FromObject(res.Value!)["ResponseData"]!;
    }

    private static List<JToken> InvoiceRows(JToken d) =>
        d["Rows"]!.Where(r => (string)r["RowType"]! == "Invoice").ToList();

    // A1
    [Fact]
    public void A1_Cancelled_invoice_excluded_from_rows_and_totals()
    {
        using var w = new StockWorld();
        var pa = SeedPa(w);
        var live = Inv(w, pa, 1000);
        var cancelled = Inv(w, pa, 12504, status: "Cancelled");
        var d = Call(w, pa);
        var ids = InvoiceRows(d).Select(r => (long)r["InvoiceSubmissionId"]!).ToList();
        Assert.Contains(live, ids);
        Assert.DoesNotContain(cancelled, ids);
        Assert.Equal(1000m, (decimal)d["TotalCollected"]!);
        Assert.Equal(1000m, (decimal)d["TotalPending"]!);
    }

    // A2
    [Fact]
    public void A2_Unconfirmed_row_carries_handover_fields()
    {
        using var w = new StockWorld();
        var pa = SeedPa(w);
        var done = new DateTime(2026, 10, 20, 8, 30, 0, DateTimeKind.Utc);
        var a = Inv(w, pa, 500, pendingHandover: true, doneAt: done, mode: "Cash");
        var b = Inv(w, pa, 700);
        var rows = InvoiceRows(Call(w, pa));
        var ra = rows.Single(r => (long)r["InvoiceSubmissionId"]! == a);
        var rb = rows.Single(r => (long)r["InvoiceSubmissionId"]! == b);
        Assert.NotNull(ra["PendingHandover"]);
        Assert.True((bool)ra["PendingHandover"]!);
        Assert.NotNull(ra["HandoverDoneAt"]);
        Assert.Equal(Pkt.Iso(done), (string)ra["HandoverDoneAt"]!);
        Assert.Equal("Cash", (string)ra["PaymentMode"]!);
        Assert.NotNull(rb["PendingHandover"]);
        Assert.False((bool)rb["PendingHandover"]!);
        Assert.Equal(JTokenType.Null, rb["HandoverDoneAt"]!.Type);
        Assert.Equal("", (string)rb["PaymentMode"]!);   // null mode -> ""
    }

    // A5
    [Fact]
    public void A5_Confirmed_invoice_not_in_rows_but_in_totals()
    {
        using var w = new StockWorld();
        var pa = SeedPa(w);
        var conf = Inv(w, pa, 2000, confirmed: true);
        var open = Inv(w, pa, 300);
        var d = Call(w, pa);
        var ids = InvoiceRows(d).Select(r => (long)r["InvoiceSubmissionId"]!).ToList();
        Assert.Equal(new[] { open }, ids);
        Assert.DoesNotContain(conf, ids);
        Assert.Equal(2300m, (decimal)d["TotalCollected"]!);
        Assert.Equal(2000m, (decimal)d["TotalConfirmed"]!);
        Assert.Equal(300m, (decimal)d["TotalPending"]!);
    }

    // A4 golden numbers (no cancelled invoices): invoices + direct sale + adjustment
    [Fact]
    public void A4_TotalPending_golden_numbers_unchanged_without_cancelled()
    {
        using var w = new StockWorld();
        var pa = SeedPa(w);
        Inv(w, pa, 1000);
        Inv(w, pa, 2500, confirmed: true);
        Inv(w, pa, 400, pendingHandover: true, mode: "Cash");
        Inv(w, pa, 0);                       // TotalAmount > 0 filter still applies
        DirectSaleCash(w, pa, 150, "B1");
        using (var db = w.NewContext())
        {
            db.PaPayableAdjustments.Add(new PaPayableAdjustment { PaId = pa, DoctorId = w.DoctorId, Amount = -50, Reason = "t" });
            db.SaveChanges();
        }
        var d = Call(w, pa);
        Assert.Equal(4050m, (decimal)d["TotalCollected"]!);  // 1000+2500+400+150
        Assert.Equal(2500m, (decimal)d["TotalConfirmed"]!);
        Assert.Equal(1500m, (decimal)d["TotalPending"]!);    // 4050-2500-50
    }

    // direct-sale rows unchanged (exact field set)
    [Fact]
    public void DirectSale_row_shape_unchanged()
    {
        using var w = new StockWorld();
        var pa = SeedPa(w);
        DirectSaleCash(w, pa, 150, "B1");
        var row = Call(w, pa)["Rows"]!.Single(r => (string)r["RowType"]! == "DirectSale");
        var props = ((JObject)row).Properties().Select(p => p.Name).OrderBy(x => x).ToList();
        var expected = new[] { "RowType", "InvoiceSubmissionId", "ChildId", "Date", "PatientName", "Amount", "IsConfirmed", "DirectSaleBillNo" }.OrderBy(x => x).ToList();
        Assert.Equal(expected, props);
        Assert.Equal(150m, (decimal)row["Amount"]!);
        Assert.Equal("B1", (string)row["DirectSaleBillNo"]!);
    }

    // clinic filter
    [Fact]
    public void ClinicId_filter_still_works()
    {
        using var w = new StockWorld();
        var pa = SeedPa(w);
        var a = Inv(w, pa, 100, clinic: w.ClinicA);
        var b = Inv(w, pa, 200, clinic: w.ClinicB);
        var d = Call(w, pa, w.ClinicB);
        Assert.Equal(new[] { b }, InvoiceRows(d).Select(r => (long)r["InvoiceSubmissionId"]!).ToArray());
        Assert.Equal(200m, (decimal)d["TotalCollected"]!);
        Assert.Equal(300m, (decimal)Call(w, pa)["TotalCollected"]!);
    }

    // Owner's rule, 26 Dec 2026: the doctor's Confirm ends the PA's liability for that cash.
    private static decimal Held(StockWorld w, long paId)
    {
        using var db = w.NewContext();
        var res = (OkObjectResult)new PaCashHandoverController(db).GetOutstanding(w.DoctorId);
        var total = JObject.FromObject(res.Value!)["ResponseData"]!["Outstanding"]!
            .Where(o => (long)o["PaId"]! == paId).Sum(o => (decimal)o["PendingCash"]!);
        var single = (OkObjectResult)new PaCashHandoverController(db).GetCashInHand(paId, w.ClinicA);
        Assert.Equal(total, (decimal)JObject.FromObject(single.Value!)["ResponseData"]!);   // both screens agree
        return total;
    }

    [Fact]
    public void Held_cash_is_unconfirmed_cash_only()
    {
        using var w = new StockWorld();
        var pa = SeedPa(w);
        Inv(w, pa, 1000, mode: "Cash");
        Inv(w, pa, 9000, confirmed: true, mode: "Cash");
        Inv(w, pa, 4000, mode: "Online");
        Inv(w, pa, 5000, status: "Cancelled", mode: "Cash");
        Inv(w, pa, 300);                                   // no mode saved: listed as cash
        DirectSaleCash(w, pa, 200, "B-1");
        Assert.Equal(1500m, Held(w, pa));
    }

    [Fact]
    public void Confirming_everything_clears_the_PA()
    {
        using var w = new StockWorld();
        var pa = SeedPa(w);
        Inv(w, pa, 1000, mode: "Cash");
        DirectSaleCash(w, pa, 200, "B-1");
        Assert.Equal(1200m, Held(w, pa));
        Assert.Equal(1200m, (decimal)Call(w, pa)["TotalPending"]!);
        using (var db = w.NewContext())
        {
            db.BypassInventoryWriterCheck = true;
            foreach (var i in db.InvoiceSubmissions.Where(i => i.PaId == pa)) i.IsConfirmedByDoctor = true;
            foreach (var d in db.DirectSales.Where(d => d.PaymentCollectorPaId == pa)) d.IsConfirmedByDoctor = true;
            db.SaveChanges();
        }
        Assert.Equal(0m, Held(w, pa));
        Assert.Equal(0m, (decimal)Call(w, pa)["TotalPending"]!);
    }

    [Fact]
    public void An_old_confirmed_handover_does_not_clear_the_cash_twice()
    {
        using var w = new StockWorld();
        var pa = SeedPa(w);
        Inv(w, pa, 1000, mode: "Cash");
        using (var db = w.NewContext())
        {
            db.PaCashHandovers.Add(new PaCashHandover { PaId = pa, ClinicId = w.ClinicA, DoctorId = w.DoctorId,
                Amount = 700, Status = "Confirmed", CreatedAt = DateTime.UtcNow });
            db.SaveChanges();
        }
        Assert.Equal(1000m, Held(w, pa));
    }

    [Fact]
    public void Invoice_without_a_clinic_uses_the_patients_clinic()
    {
        using var w = new StockWorld();
        var pa = SeedPa(w);
        var id = Inv(w, pa, 800, mode: "Cash");
        long childClinic;
        using (var db = w.NewContext())
        {
            db.InvoiceSubmissions.Single(i => i.Id == id).ClinicId = null;
            db.SaveChanges();
            childClinic = db.Childs.Single(c => c.Id == w.ChildId).ClinicId;
        }
        using var db2 = w.NewContext();
        var res = (OkObjectResult)new PaCashHandoverController(db2).GetOutstanding(w.DoctorId);
        var row = JObject.FromObject(res.Value!)["ResponseData"]!["Outstanding"]!.Single(o => (long)o["PaId"]! == pa);
        Assert.Equal(childClinic, (long)row["ClinicId"]!);
        Assert.Equal(800m, (decimal)row["PendingCash"]!);
    }

    // The web card adds up the payment rows itself once a date or type filter is on. Its rule (VacDoc
    // payment-reconciliation-panel isHeldCash) is repeated here: both ways must give the same total.
    [Fact]
    public void Payment_rows_add_up_to_the_same_held_cash()
    {
        using var w = new StockWorld();
        var pa = SeedPa(w);
        Inv(w, pa, 1000, mode: "Cash");
        Inv(w, pa, 9000, confirmed: true, mode: "Cash");
        Inv(w, pa, 4000, mode: "Online");
        Inv(w, pa, 5000, status: "Cancelled", mode: "Cash");
        Inv(w, pa, 300);                                   // no mode saved
        DirectSaleCash(w, pa, 200, "B-1");
        DirectSaleCash(w, pa, 700, "B-2");
        DirectSaleCash(w, pa, 60, "B-3");
        using (var db = w.NewContext())
        {
            db.BypassInventoryWriterCheck = true;
            db.DirectSales.Single(d => d.SaleBillNo == "B-2").IsConfirmedByDoctor = true;
            var notPaidYet = db.DirectSales.Single(d => d.SaleBillNo == "B-3");
            notPaidYet.IsPaymentCollected = false; notPaidYet.IsPaymentApproved = false;
            db.SaveChanges();
        }
        using var db2 = w.NewContext();
        var res = (OkObjectResult)new PaCashHandoverController(db2).GetReconciliation(w.DoctorId);
        var rows = JObject.FromObject(res.Value!)["ResponseData"]!.Where(r => (long?)r["PaId"] == pa && !(bool)r["IsConfirmed"]!);
        var fromRows = rows.Where(r =>
                ((string)r["RowType"]! == "Invoice" && (string)r["PaymentMode"]! != "Online")
                || ((string)r["RowType"]! == "DirectSale" && (string)r["PaymentMode"]! == "Cash"))
            .Sum(r => (decimal)r["Amount"]!);
        Assert.Equal(1500m, fromRows);
        Assert.Equal(fromRows, Held(w, pa));
    }

    [Fact]
    public void New_handovers_are_refused()
    {
        using var w = new StockWorld();
        var pa = SeedPa(w);
        Inv(w, pa, 1000, mode: "Cash");
        using var db = w.NewContext();
        var res = (OkObjectResult)new PaCashHandoverController(db).CreateHandover(
            new VaccineAPI.ModelDTO.PaCashHandoverDTO { PaId = pa, ClinicId = w.ClinicA, DoctorId = w.DoctorId });
        Assert.False((bool)JObject.FromObject(res.Value!)["IsSuccess"]!);
        Assert.Empty(db.PaCashHandovers.ToList());
        Assert.Equal(1000m, Held(w, pa));
    }
}
