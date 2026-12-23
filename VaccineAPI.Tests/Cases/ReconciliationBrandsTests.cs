using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using VaccineAPI.Controllers;
using VaccineAPI.Models;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases;

/// <summary>
/// VCDOCTOR_CARD_BRANDS_SPEC.md: reconciliation rows carry Vaccines = the brands given on that invoice
/// (distinct, in the order given) or the direct-sale bill's items ("Name ×qty" when more than one).
/// </summary>
public class ReconciliationBrandsTests
{
    private static IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>()).Build();

    private static long NewPa(VaccineAPI.Models.Context db, long doctorId)
    {
        var u = new User { MobileNumber = "33" + Guid.NewGuid().ToString("N")[..8], Password = "x", UserType = "PA", CountryCode = "92" };
        db.Users.Add(u); db.SaveChanges();
        var pa = new PersonalAssistant { Name = "Atif", DoctorId = doctorId, UserId = u.Id, IsActive = true };
        db.PersonalAssistant.Add(pa); db.SaveChanges();
        return pa.Id;
    }

    private static List<Newtonsoft.Json.Linq.JToken> Rows(StockWorld w)
    {
        using var db = w.NewContext();
        var res = (OkObjectResult)new PaCashHandoverController(db, Config()).GetReconciliation(w.DoctorId);
        return Newtonsoft.Json.Linq.JObject.FromObject(res.Value!)["ResponseData"]!.ToList();
    }

    [Fact]
    public void Invoice_row_lists_brands_given_distinct_in_order()
    {
        using var w = new StockWorld();
        using (var db = w.NewContext())
        {
            var paId = NewPa(db, w.DoctorId);
            var second = new Brand { Name = "BRANDY", Manufacturer = "M", Route = "IM" };
            db.Brands.Add(second); db.SaveChanges();
            var inv = new InvoiceSubmission
            {
                ChildId = w.ChildId, DoctorId = w.DoctorId, PaId = paId, ClinicId = w.ClinicA,
                InvoiceDate = DateTime.UtcNow, SubmittedAt = DateTime.UtcNow, TotalAmount = 5000, PaymentMode = "Online"
            };
            db.InvoiceSubmissions.Add(inv); db.SaveChanges();
            var s2 = db.Schedules.First(x => x.Id == w.Schedule2Id);     // given second, earlier brand order must follow GivenDate
            s2.IsDone = true; s2.GivenDate = DateTime.UtcNow.AddMinutes(5); s2.InvoiceSubmissionId = inv.Id; s2.BrandId = second.Id;
            var s1 = db.Schedules.First(x => x.Id == w.Schedule1Id);
            s1.IsDone = true; s1.GivenDate = DateTime.UtcNow; s1.InvoiceSubmissionId = inv.Id; s1.BrandId = w.BrandId;
            db.SaveChanges();
        }
        var row = Rows(w).First(r => (string)r["RowType"]! == "Invoice");
        Assert.Equal("BRANDX, BRANDY", (string)row["Vaccines"]!);
    }

    [Fact]
    public void Same_brand_twice_shows_once_and_ungiven_dose_is_left_out()
    {
        using var w = new StockWorld();
        using (var db = w.NewContext())
        {
            var paId = NewPa(db, w.DoctorId);
            var inv = new InvoiceSubmission
            {
                ChildId = w.ChildId, DoctorId = w.DoctorId, PaId = paId, ClinicId = w.ClinicA,
                InvoiceDate = DateTime.UtcNow, SubmittedAt = DateTime.UtcNow, TotalAmount = 5000, PaymentMode = "Cash"
            };
            db.InvoiceSubmissions.Add(inv); db.SaveChanges();
            foreach (var s in db.Schedules.Where(x => x.Id == w.Schedule1Id || x.Id == w.Schedule2Id))
            {
                s.IsDone = true; s.GivenDate = DateTime.UtcNow; s.InvoiceSubmissionId = inv.Id; s.BrandId = w.BrandId;
            }
            db.SaveChanges();
        }
        Assert.Equal("BRANDX", (string)Rows(w).First(r => (string)r["RowType"]! == "Invoice")["Vaccines"]!);

        using (var db = w.NewContext())
        {
            foreach (var s in db.Schedules.Where(x => x.Id == w.Schedule1Id || x.Id == w.Schedule2Id)) s.IsDone = false;
            db.SaveChanges();
        }
        Assert.Equal("", (string)Rows(w).First(r => (string)r["RowType"]! == "Invoice")["Vaccines"]!);
    }

    [Fact]
    public void Direct_sale_row_lists_items_with_quantity()
    {
        using var w = new StockWorld();
        using (var db = w.NewContext())
        {
            var paId = NewPa(db, w.DoctorId);
            db.DirectSales.Add(new DirectSale
            {
                BrandId = w.BrandId, ClinicId = w.ClinicA, DoctorId = w.DoctorId, Quantity = 2, SalePricePerUnit = 100,
                TotalSaleValue = 200, ClientName = "Client X", SaleBillNo = "0712", PaymentCollectorPaId = paId, PaymentMode = "Cash"
            });
            db.SaveChanges();
        }
        var row = Rows(w).First(r => (string)r["RowType"]! == "DirectSale");
        Assert.Equal("BRANDX ×2", (string)row["Vaccines"]!);
    }
}
