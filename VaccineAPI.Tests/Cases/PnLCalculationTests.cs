using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using VaccineAPI.Controllers;
using VaccineAPI.Models;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases;

/// <summary>
/// P&L (GET /api/pnl) calculation rules:
///  1. Shared expenses are split across ALL the doctor's clinics, even when one clinic is requested.
///  2. Depreciated mode charges capital bought before the range for the days of its life inside it.
///  3. Loss-making clinics take 0% of shared expenses (never a negative share).
///  4. Vaccine revenue goes to the clinic whose stock was used (StockClinicId), same as its cost.
///  5. Stock write-offs appear as a "Stock Loss" direct expense; reversed write-offs do not.
/// </summary>
public class PnLCalculationTests
{
    private static readonly DateTime From = new DateTime(2026, 7, 1);
    private static readonly DateTime To = new DateTime(2026, 7, 31);
    private static readonly DateTime InRange = new DateTime(2026, 7, 10);

    private static void GiveDose(StockWorld w, long scheduleId, long stockClinicId, decimal amount, decimal cost)
    {
        using var db = w.NewContext();
        var s = db.Schedules.Single(x => x.Id == scheduleId);
        s.IsDone = true;
        s.GivenDate = InRange;
        s.StockClinicId = stockClinicId;
        s.Amount = amount;
        s.VaccineCost = cost;
        db.SaveChanges();
    }

    private static void AddExpense(StockWorld w, decimal amount, bool shared, long? clinicId = null,
        string type = "Recurring", DateTime? date = null, decimal? lifeYrs = null)
    {
        using var db = w.NewContext();
        db.Expenses.Add(new Expense
        {
            DoctorId = w.DoctorId, ClinicId = clinicId, IsShared = shared, Amount = amount,
            ExpenseDate = date ?? InRange, Category = "Salary", ExpenseType = type, ExpectedLifeYrs = lifeYrs
        });
        db.SaveChanges();
    }

    private static JObject PnL(StockWorld w, long? clinicId = null, string mode = "operational")
    {
        using var db = w.NewContext();
        var res = (OkObjectResult)new PnLController(db).GetPnL(w.DoctorId, clinicId, From, To, mode).Result;
        var j = JObject.FromObject(res.Value!);
        Assert.True((bool)j["IsSuccess"]!);
        return (JObject)j["ResponseData"]!;
    }

    private static JObject Clinic(JObject r, long id) =>
        (JObject)((JArray)r["Clinics"]!).Single(c => (long)c["ClinicId"]! == id);

    [Fact]
    public void Single_clinic_view_carries_only_its_share_of_shared_expenses()
    {
        using var w = new StockWorld();
        GiveDose(w, w.Schedule1Id, w.ClinicA, 300, 0);
        GiveDose(w, w.Schedule2Id, w.ClinicB, 100, 0);
        AddExpense(w, 400, shared: true);

        var b = PnL(w, w.ClinicB);
        Assert.Single((JArray)b["Clinics"]!);
        Assert.Equal(100m, (decimal)Clinic(b, w.ClinicB)["SharedExpenseShare"]!);
        Assert.Equal(25m, (decimal)Clinic(b, w.ClinicB)["SharedExpenseSharePercent"]!);
        Assert.Equal(100m, (decimal)b["Consolidated"]!["SharedExpensesTotal"]!);
        Assert.Equal(0m, (decimal)b["Consolidated"]!["NetPnL"]!);

        var all = PnL(w);
        Assert.Equal(400m, (decimal)all["Consolidated"]!["SharedExpensesTotal"]!);
        Assert.Equal(0m, (decimal)all["Consolidated"]!["NetPnL"]!);
    }

    [Fact]
    public void Loss_making_clinic_takes_no_share_and_others_never_exceed_100_percent()
    {
        using var w = new StockWorld();
        GiveDose(w, w.Schedule1Id, w.ClinicA, 100, 0);
        GiveDose(w, w.Schedule2Id, w.ClinicB, 0, 50);   // B income = -50
        AddExpense(w, 100, shared: true);

        var r = PnL(w);
        Assert.Equal(100m, (decimal)Clinic(r, w.ClinicA)["SharedExpenseShare"]!);
        Assert.Equal(100m, (decimal)Clinic(r, w.ClinicA)["SharedExpenseSharePercent"]!);
        Assert.Equal(0m, (decimal)Clinic(r, w.ClinicB)["SharedExpenseShare"]!);
        Assert.Equal(-50m, (decimal)Clinic(r, w.ClinicB)["NetPnL"]!);
    }

    [Fact]
    public void Vaccine_revenue_goes_to_the_clinic_whose_stock_was_used()
    {
        using var w = new StockWorld();                  // child is registered at clinic A
        GiveDose(w, w.Schedule1Id, w.ClinicB, 100, 60);  // given from clinic B's stock

        var r = PnL(w);
        Assert.Equal(0m, (decimal)Clinic(r, w.ClinicA)["VaccineRevenue"]!);
        Assert.Equal(100m, (decimal)Clinic(r, w.ClinicB)["VaccineRevenue"]!);
        Assert.Equal(40m, (decimal)Clinic(r, w.ClinicB)["VaccineProfit"]!);
    }

    [Fact]
    public void Depreciation_charges_assets_bought_before_the_range()
    {
        using var w = new StockWorld();
        // 1-year life = 365 days → Rs 1/day. Bought 2026-06-01, so all 31 July days are inside its life.
        AddExpense(w, 365, shared: false, clinicId: w.ClinicA, type: "Capital",
            date: new DateTime(2026, 6, 1), lifeYrs: 1);

        Assert.Equal(31m, (decimal)PnL(w, mode: "depreciated")["Consolidated"]!["TotalDirectExpenses"]!);
        Assert.Equal(0m, (decimal)PnL(w, mode: "fullCapital")["Consolidated"]!["TotalDirectExpenses"]!);
        Assert.Equal(0m, (decimal)PnL(w, mode: "operational")["Consolidated"]!["TotalDirectExpenses"]!);
    }

    [Fact]
    public void Depreciation_stops_when_the_assets_life_has_ended()
    {
        using var w = new StockWorld();
        AddExpense(w, 365, shared: false, clinicId: w.ClinicA, type: "Capital",
            date: new DateTime(2025, 1, 1), lifeYrs: 1);  // life ended Dec 2025

        Assert.Equal(0m, (decimal)PnL(w, mode: "depreciated")["Consolidated"]!["TotalDirectExpenses"]!);
    }

    [Fact]
    public void Stock_write_offs_show_as_stock_loss_and_reversed_ones_do_not()
    {
        using var w = new StockWorld();
        using (var db = w.NewContext())
        {
            db.BypassInventoryWriterCheck = true;
            var kept = new InventoryTransaction
            {
                DoctorId = w.DoctorId, ClinicId = w.ClinicA, BrandId = w.BrandId, QuantityDelta = -2,
                UnitCost = 50, SourceType = InventoryTransactionType.Expiry, SourceId = 1, EventDate = InRange
            };
            var undone = new InventoryTransaction
            {
                DoctorId = w.DoctorId, ClinicId = w.ClinicA, BrandId = w.BrandId, QuantityDelta = -5,
                UnitCost = 50, SourceType = InventoryTransactionType.AdjustLoss, SourceId = 2, EventDate = InRange
            };
            db.InventoryTransactions.AddRange(kept, undone);
            db.SaveChanges();
            db.InventoryTransactions.Add(new InventoryTransaction
            {
                DoctorId = w.DoctorId, ClinicId = w.ClinicA, BrandId = w.BrandId, QuantityDelta = 5,
                UnitCost = 50, SourceType = InventoryTransactionType.AdjustReverse, SourceId = 2,
                EventDate = InRange, ReversesTransactionId = undone.Id
            });
            db.SaveChanges();
        }

        var a = Clinic(PnL(w), w.ClinicA);
        var loss = ((JArray)a["ExpensesByCategory"]!).Single(c => (string)c["Category"]! == "Stock Loss");
        Assert.Equal(100m, (decimal)loss["Amount"]!);
        Assert.Equal(100m, (decimal)a["DirectExpenses"]!);
    }
}
