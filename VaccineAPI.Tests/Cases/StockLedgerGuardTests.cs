using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using VaccineAPI.Controllers;
using VaccineAPI.ModelDTO;
using VaccineAPI.Models;
using VaccineAPI.Services;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases;

/// <summary>
/// Regression tests for the clinic 32 stock investigation (docs/stock/LIVE_AUDIT_2026-12-31.md).
/// Every test here failed on 3fb5c9f, except those marked "must keep working".
/// </summary>
public class StockLedgerGuardTests
{
    // ------------------------------------------------------------------ helpers

    private static void Seed(StockWorld w, Action<Context> work)
    {
        using var db = w.NewContext();
        db.BypassInventoryWriterCheck = true;   // reproduces rows written by old code or by hand
        work(db);
        db.SaveChanges();
    }

    /// <summary>The ungive exactly as code before 9d41cfb wrote it: +1 on the batch, no link to the give.</summary>
    private static void LegacyUnlinkedUngive(StockWorld w, long scheduleId)
    {
        Seed(w, db =>
        {
            var give = db.InventoryTransactions.Where(t => t.SourceId == scheduleId && t.SourceType == InventoryTransactionType.Administer)
                .OrderByDescending(t => t.Id).First();
            var batch = db.Stocks.Single(s => s.Id == give.StockId);
            batch.Quantity += 1; batch.IsClosed = false;
            db.BrandAmounts.Single(b => b.BrandId == give.BrandId && b.ClinicId == give.ClinicId).Quantity += 1;
            db.InventoryTransactions.Add(new InventoryTransaction
            {
                DoctorId = give.DoctorId, ClinicId = give.ClinicId, BrandId = give.BrandId, StockId = give.StockId,
                BatchLot = give.BatchLot, Expiry = give.Expiry, QuantityDelta = 1, SourceType = InventoryTransactionType.Unadminister,
                SourceId = scheduleId, EventDate = StockWorld.Today, ConsumesStock = true
            });
            var s = db.Schedules.Single(x => x.Id == scheduleId);
            s.IsDone = false; s.GivenDate = null; s.BrandId = null; s.StockId = null;
        });
    }

    private static void SetInventory(StockWorld w, bool on) =>
        Seed(w, db => db.Clinics.Single(c => c.Id == w.ClinicA).MaintainInventory = on);

    private static void SetPeriodStart(StockWorld w, DateTime day) =>
        Seed(w, db => db.Clinics.Single(c => c.Id == w.ClinicA).StockPeriodStart = day);

    /// <summary>Makes stored and ledger disagree by adding a ledger row with no matching stock change (like batch 293).</summary>
    private static void AddDrift(StockWorld w, int stockId, int delta)
    {
        Seed(w, db =>
        {
            var s = db.Stocks.Single(x => x.Id == stockId);
            db.InventoryTransactions.Add(new InventoryTransaction
            {
                DoctorId = w.DoctorId, ClinicId = w.ClinicA, BrandId = s.BrandId, StockId = s.Id, BatchLot = s.BatchLot,
                QuantityDelta = delta, SourceType = InventoryTransactionType.AdjustIncrease, SourceId = 7915,
                EventDate = StockWorld.Today, ConsumesStock = true, DecisionReason = "MANUAL_CORRECTION"
            });
        });
    }

    private static T Unwrap<T>(IActionResult r, params string[] path) => (T)Result.Prop(r, path)!;

    private static BillDetailDTO LoadBill(StockWorld w, int id)
    {
        using var db = w.NewContext();
        return Unwrap<BillDetailDTO>(w.Bills(db).GetById(id).GetAwaiter().GetResult(), "ResponseData");
    }

    /// <summary>What the edit page does: load the bill, post the same lines straight back without StockId.</summary>
    private static Result.Outcome OpenAndSaveUnchanged(StockWorld w, int id)
    {
        var b = LoadBill(w, id);
        return w.EditBill(id, w.ClinicA, b.AwtPercent, b.Lines.Select(l => Kit.Line(l.BrandId, l.BatchLot, l.Quantity, l.UnitPrice, null, l.Expiry)).ToArray());
    }

    private static StockPositionRowDTO Position(StockWorld w, DateTime from, DateTime to)
    {
        using var db = w.NewContext();
        var r = new StockController(db, new InventoryTransactionService(db)).GetStockPositionReport(w.ClinicA, w.DoctorId, from, to).GetAwaiter().GetResult();
        return ((StockPositionReportDTO)Assert.IsType<OkObjectResult>(r).Value!).Rows.Single(x => x.BrandId == w.BrandId);
    }

    private static PaCashHandoverController Cash(Context db) => new PaCashHandoverController(db, new ConfigurationBuilder().Build());

    // ------------------------------------------------------------------ 1. a restore can never invent a unit

    // Give, legacy unlinked ungive, dose given again while inventory was off (no ledger row), ungive.
    // The old give was already put back, so nothing may come back a second time.
    [Fact]
    public void UngiveAfterALegacyUnlinkedUngive_DoesNotRestoreTheSameUnitTwice()
    {
        using var w = new StockWorld();
        w.PostBill(w.ClinicA, 5, 10);
        Assert.True(w.GiveDose1().IsSuccess);
        LegacyUnlinkedUngive(w, w.Schedule1Id);
        Assert.Equal(5, w.Shelf(w.ClinicA));

        SetInventory(w, false);
        Assert.True(w.GiveDose1().IsSuccess);
        Assert.True(w.UngiveDose1().IsSuccess);
        SetInventory(w, true);

        Assert.Equal(5, w.Shelf(w.ClinicA));
        w.Clean("after the second ungive");
    }

    // give G1, legacy ungive, give G2, ungive: G2 comes back once; a further ungive must not fall back to G1.
    [Fact]
    public void OnlyTheNewestGiveIsEverRestored()
    {
        using var w = new StockWorld();
        w.PostBill(w.ClinicA, 5, 10);
        Assert.True(w.GiveDose1().IsSuccess);
        LegacyUnlinkedUngive(w, w.Schedule1Id);
        Assert.True(w.GiveDose1().IsSuccess);
        Assert.Equal(4, w.Shelf(w.ClinicA));
        Assert.True(w.UngiveDose1().IsSuccess);
        Assert.Equal(5, w.Shelf(w.ClinicA));

        SetInventory(w, false);
        Assert.True(w.GiveDose1().IsSuccess);
        Assert.True(w.UngiveDose1().IsSuccess);
        SetInventory(w, true);
        Assert.Equal(5, w.Shelf(w.ClinicA));
        w.Clean("after repeated ungives");
    }

    [Fact]
    public void DeletedPatientStock_AlreadyReturnedByALegacyUngive_IsNeitherListedNorRestored()
    {
        using var w = new StockWorld();
        w.PostBill(w.ClinicA, 5, 10);
        Assert.True(w.GiveDose1().IsSuccess);
        LegacyUnlinkedUngive(w, w.Schedule1Id);
        long id = w.Schedule1Id;
        Seed(w, db => db.Schedules.Remove(db.Schedules.Single(s => s.Id == id)));

        using (var db = w.NewContext())
        {
            var rows = Unwrap<System.Collections.IEnumerable>(Cash(db).StockUsedByDeletedPatients(w.DoctorId), "ResponseData");
            Assert.Empty(rows.Cast<object>());
        }
        using (var db = w.NewContext())
            Assert.False(Result.Of(Cash(db).RestoreOrphanStock(w.DoctorId, id)).IsSuccess);
        Assert.Equal(5, w.Shelf(w.ClinicA));
        w.Clean("after the refused restore");
    }

    // must keep working: a genuinely stranded unit of a deleted patient still comes back, once
    [Fact]
    public void DeletedPatientStock_GenuinelyUsed_IsRestoredExactlyOnce()
    {
        using var w = new StockWorld();
        w.PostBill(w.ClinicA, 5, 10);
        Assert.True(w.GiveDose1().IsSuccess);
        long id = w.Schedule1Id;
        Seed(w, db => db.Schedules.Remove(db.Schedules.Single(s => s.Id == id)));
        using (var db = w.NewContext()) Assert.True(Result.Of(Cash(db).RestoreOrphanStock(w.DoctorId, id)).IsSuccess);
        using (var db = w.NewContext()) Assert.False(Result.Of(Cash(db).RestoreOrphanStock(w.DoctorId, id)).IsSuccess);
        Assert.Equal(5, w.Shelf(w.ClinicA));
        w.Clean("after the restore");
    }

    // ------------------------------------------------------------------ 2. no unit is stranded

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BulkUngiveWhileInventoryIsSwitchedOff_StillReturnsTheUnit(bool sendBrands)
    {
        using var w = new StockWorld();
        w.PostBill(w.ClinicA, 5, 10);
        var (_, s) = w.AddChild();
        Assert.True(w.BulkGive(s, w.BrandId, s).IsSuccess);
        Assert.Equal(4, w.Shelf(w.ClinicA));
        SetInventory(w, false);
        Assert.True(w.BulkUngive(s, w.BrandId, sendBrands, s).IsSuccess);
        SetInventory(w, true);
        Assert.Equal(5, w.Shelf(w.ClinicA));
        w.Clean("bulk ungive with inventory off");
    }

    [Fact]
    public void BrandCorrectionWhileInventoryIsSwitchedOff_ReturnsTheFirstBrandsUnit()
    {
        using var w = new StockWorld();
        long b2 = w.AddBrand("BRANDY");
        w.PostBill(w.ClinicA, 5, 10);
        Assert.True(w.GiveDose1().IsSuccess);
        SetInventory(w, false);
        Assert.True(w.GiveDose1(b2).IsSuccess);
        SetInventory(w, true);
        Assert.Equal(5, w.Shelf(w.ClinicA));
        w.Clean("brand corrected with inventory off");
    }

    // ------------------------------------------------------------------ 3. ungive is dated on the dose it undoes

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UngiveOfABackdatedDose_IsDatedOnTheDose_NotOnToday(bool bulk)
    {
        using var w = new StockWorld();
        var day = StockWorld.Today.AddDays(-3);
        SetPeriodStart(w, day.AddDays(-10));
        w.PostBill(w.ClinicA, 5, 10, date: day.AddDays(-1));
        Assert.True(w.Give(w.Schedule1Id, w.ChildId, (int)w.Dose1Id, date: day, reRecord: false).IsSuccess);
        if (bulk) Assert.True(w.BulkUngive(w.Schedule1Id, w.BrandId, true, w.Schedule1Id).IsSuccess);
        else Assert.True(w.UngiveDose1().IsSuccess);

        var row = w.Ledger(InventoryTransactionType.Unadminister).Single();
        Assert.Equal(1, row.QuantityDelta);
        Assert.Equal(day, row.EventDate);
    }

    // The app tells the doctor "Undoing it returns no stock": the shelf was counted at the reset, so a
    // dose from before it can never add a unit, even when its old ledger row did take one.
    [Fact]
    public void UngiveOfADoseFromBeforeTheStockReset_ReturnsNoStock()
    {
        using var w = new StockWorld();
        var day = StockWorld.Today.AddDays(-3);
        w.PostBill(w.ClinicA, 5, 10, date: day);
        Assert.True(w.Give(w.Schedule1Id, w.ChildId, (int)w.Dose1Id, date: day, reRecord: false).IsSuccess);
        Assert.Equal(4, w.Shelf(w.ClinicA));
        SetPeriodStart(w, StockWorld.Today.AddDays(-1));
        using (var db = w.NewContext())
        {
            var r = w.Schedules(db).Update(new ScheduleDTO { Id = w.Schedule1Id, ChildId = w.ChildId, DoseId = (int)w.Dose1Id, DoctorId = w.DoctorId,
                IsDone = false, IsSkip = false, Date = StockWorld.Today, ConfirmPreResetUngive = true });
            Assert.True(r.IsSuccess, r.Message);
        }
        Assert.Equal(4, w.Shelf(w.ClinicA));
        var row = w.Ledger(InventoryTransactionType.Unadminister).Single();
        Assert.Equal(0, row.QuantityDelta);
        Assert.Equal(StockWorld.Today, row.EventDate);
        w.Clean("after undoing a pre-reset dose");
    }

    // ------------------------------------------------------------------ 4. bills

    [Fact]
    public void OpeningABillWithAwtAndSavingItUnchanged_ChangesNoPrice()
    {
        using var w = new StockWorld();
        var (o, bill) = w.CreateBill(w.ClinicA, 5m, Kit.Line(w.BrandId, "L1", 10, 100), Kit.Line(w.BrandId, "L2", 3, 33.33m), Kit.Line(w.BrandId, "L3", 7, 1234.56m));
        Assert.True(o.IsSuccess, o.Message);
        var before = w.Stocks().Select(s => s.StockAmount).ToList();
        var first = LoadBill(w, bill);
        Assert.Equal(100m, first.Lines.First(l => l.BatchLot == "L1").UnitPrice);
        for (int i = 0; i < 5; i++) Assert.True(OpenAndSaveUnchanged(w, bill).IsSuccess);
        Assert.Equal(before, w.Stocks().Select(s => s.StockAmount).ToList());
        Assert.Equal(first.TotalPayable, LoadBill(w, bill).TotalPayable);
        Assert.DoesNotContain(w.Ledger(InventoryTransactionType.BillEdit), t => t.DecisionReason == "COST_EDIT");
    }

    // The database compares text ignoring case; the edit must too, or the line is taken off and never put back.
    [Theory]
    [InlineData("ab1", "AB1", true, 0)]      // nothing used yet: the whole line vanished (stored 0)
    [InlineData("ab1", "AB1", true, 2)]      // some used: the edit was refused with a wrong reason
    [InlineData("ab1", "AB1", false, 2)]
    [InlineData("L1", "L1 ", false, 0)]
    public void RetypingALotInAnotherCaseOrWithASpace_KeepsTheStock(string was, string now, bool sameTextInDatabase, int used)
    {
        using var w = new StockWorld(noCaseLots: sameTextInDatabase);
        var (o, bill) = w.CreateBill(w.ClinicA, 0, Kit.Line(w.BrandId, was, 10, 10));
        Assert.True(o.IsSuccess, o.Message);
        w.GiveViaService(w.ClinicA, used);
        var e = w.EditBill(bill, w.ClinicA, 0, Kit.Line(w.BrandId, now, 10, 10));
        Assert.True(e.IsSuccess, e.Message);
        var s = w.Stocks().Single();
        Assert.Equal(10 - used, s.Quantity);
        Assert.Equal(10, s.OriginalQuantity);
        w.Clean("after the lot was retyped");
    }

    // must keep working: two lots on one bill that differ only by case stay two batches when edited
    [Fact]
    public void ExactLotMatchIsPreferredOverACaseInsensitiveOne()
    {
        using var w = new StockWorld();
        var (o, bill) = w.CreateBill(w.ClinicA, 0, Kit.Line(w.BrandId, "ab1", 10, 10), Kit.Line(w.BrandId, "ZZ", 4, 10));
        Assert.True(o.IsSuccess, o.Message);
        Seed(w, db => db.Stocks.Single(x => x.BatchLot == "ZZ").BatchLot = "AB1");   // older rows can look like this
        Assert.True(w.EditBill(bill, w.ClinicA, 0, Kit.Line(w.BrandId, "AB1", 6, 10), Kit.Line(w.BrandId, "ab1", 10, 10)).IsSuccess);
        Assert.Equal(10, w.Stocks().Single(s => s.BatchLot == "ab1").Quantity);
        Assert.Equal(6, w.Stocks().Single(s => s.BatchLot == "AB1").Quantity);
        w.Clean("after editing case twins");
    }

    // ------------------------------------------------------------------ 5. a received transfer is not a purchase

    private static (StockWorld w, int bill, int stockId) Transferred()
    {
        var w = new StockWorld();
        w.CreateBill(w.ClinicA, 0, Kit.Line(w.BrandId, "L1", 10, 10));
        Assert.True(w.Transfer(w.ClinicA, w.ClinicB, Kit.XItem(w.BrandId, "L1", 4)).IsSuccess);
        using var db = w.NewContext();
        var b = db.Bills.Include(x => x.Stocks).Single(x => x.BillNo.StartsWith("XFER-"));
        return (w, b.Id, b.Stocks.Single().Id);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(2)]
    public void TransferBill_QuantityCannotBeEdited(int qty)
    {
        var (w, bill, _) = Transferred();
        using (w)
        {
            var before = w.Snapshot();
            Assert.False(w.EditBill(bill, w.ClinicB, 0, Kit.Line(w.BrandId, "L1", qty, 10)).IsSuccess);
            Assert.Equal(before, w.Snapshot());
        }
    }

    // owner decision 2026-12-31: more stock is a new transfer, never an extra line on the old transfer's bill
    [Fact]
    public void TransferBill_ALineCannotBeAdded_ButTheRestCanBeEdited()
    {
        var (w, bill, _) = Transferred();
        using (w)
        {
            var before = w.Snapshot();
            var o = w.EditBill(bill, w.ClinicB, 0, Kit.Line(w.BrandId, "L1", 4, 10), Kit.Line(w.BrandId, "NEW", 6, 10));
            Assert.False(o.IsSuccess);
            Assert.Contains("new transfer", o.Message);
            Assert.Equal(before, w.Snapshot());
            Assert.True(w.EditBill(bill, w.ClinicB, 0, Kit.Line(w.BrandId, "L1", 4, 12)).IsSuccess);
            Assert.True(w.Transfer(w.ClinicA, w.ClinicB, Kit.XItem(w.BrandId, "L1", 6)).IsSuccess);
            Assert.Equal(10, w.Shelf(w.ClinicB));
            w.Clean("after a second transfer");
        }
    }

    [Fact]
    public void TransferBill_CannotBeReversedAsAPurchase_AndTheTransferCanStillBeUndone()
    {
        var (w, bill, _) = Transferred();
        using (w)
        {
            var before = w.Snapshot();
            var o = w.ReverseBill(bill, force: true);
            Assert.False(o.IsSuccess);
            Assert.Contains("transfer", o.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, w.Snapshot());
            Assert.True(w.DeleteTransfer(w.TransferIds().Single()).IsSuccess);
            Assert.Equal(10, w.Shelf(w.ClinicA));
            Assert.Equal(0, w.Shelf(w.ClinicB));
            w.Clean("after the transfer was undone");
        }
    }

    [Fact]
    public void TransferBill_CannotBeSplit()
    {
        var (w, bill, stockId) = Transferred();
        using (w)
        {
            Assert.True(w.Sell(w.ClinicB, Kit.SaleItem(w.BrandId, "L1", 1)).IsSuccess);
            var before = w.Snapshot();
            using (var db = w.NewContext())
                Assert.False(Result.Of(w.Bills(db).SplitConsumed(bill, stockId).GetAwaiter().GetResult()).IsSuccess);
            Assert.Equal(before, w.Snapshot());
        }
    }

    [Fact]
    public void Transfer_ToAnotherDoctorsClinic_IsRefused()
    {
        using var w = new StockWorld();
        w.CreateBill(w.ClinicA, 0, Kit.Line(w.BrandId, "L1", 10, 10));
        long other = 0;
        Seed(w, db =>
        {
            var u = new User { MobileNumber = "3222222222", Password = "x", UserType = "DOCTOR", CountryCode = "92" };
            db.Users.Add(u); db.SaveChanges();
            var d = new Doctor { FirstName = "Two", UserId = u.Id, AllowInventory = true };
            db.Doctors.Add(d); db.SaveChanges();
            var c = new Clinic { Name = "Theirs", DoctorId = d.Id, IsOnline = true, MaintainInventory = true };
            db.Clinics.Add(c); db.SaveChanges();
            other = c.Id;
        });
        var before = w.Snapshot();
        Assert.False(w.Transfer(w.ClinicA, other, Kit.XItem(w.BrandId, "L1", 4)).IsSuccess);
        Assert.Equal(before, w.Snapshot());
    }

    [Fact]
    public void Transfer_KeepsTheSourceBatchsExpiry_WhateverTheRequestSays()
    {
        using var w = new StockWorld();
        w.CreateBill(w.ClinicA, 0, Kit.Line(w.BrandId, "L1", 10, 10));
        var item = Kit.XItem(w.BrandId, "L1", 4);
        item.ExpiryDate = StockWorld.Expiry.AddYears(5);
        Assert.True(w.Transfer(w.ClinicA, w.ClinicB, item).IsSuccess);
        Assert.Equal(StockWorld.Expiry, w.Stocks().Single(s => s.ClinicId == w.ClinicB).Expiry);
    }

    // ------------------------------------------------------------------ 6. reports close on what is on the shelf

    [Fact]
    public void PositionReport_ClosesOnTheShelf_AfterAWriteOffAnExpiryAndASplit()
    {
        using var w = new StockWorld();
        var (_, bill) = w.CreateBill(w.ClinicA, 0, Kit.Line(w.BrandId, "L1", 20, 10));
        int stockId = w.Stocks().Single().Id;
        w.GiveViaService(w.ClinicA, 3);
        foreach (var (kind, n) in new[] { ("Wastage", 4), ("Expiry", 2) })
        {
            using var db = w.NewContext();
            Assert.True(Result.Of(w.Adjusts(db).WriteOff(new WriteOffDTO { DoctorId = w.DoctorId, ClinicId = w.ClinicA, StockId = stockId,
                Quantity = n, Kind = kind, Reason = "r", Date = StockWorld.Today }).GetAwaiter().GetResult()).IsSuccess);
        }
        using (var db = w.NewContext())
            Assert.True(Result.Of(w.Bills(db).SplitConsumed(bill, stockId).GetAwaiter().GetResult()).IsSuccess);

        var r = Position(w, StockWorld.Today, StockWorld.Today);
        Assert.Equal(11, w.Shelf(w.ClinicA));
        Assert.Equal(11, r.Closing);
        Assert.Equal(20, r.Purchased);
        Assert.Equal(-6, r.Adjusted);
        Assert.Equal(3, r.Given);
        // and tomorrow opens where today closed
        Assert.Equal(r.Closing, Position(w, StockWorld.Today.AddDays(1), StockWorld.Today.AddDays(1)).Opening);
    }

    // ------------------------------------------------------------------ 7. adjustments

    [Fact]
    public void Loss_ComesOffTheExpiryTheUserPicked()
    {
        using var w = new StockWorld();
        var later = StockWorld.Expiry.AddYears(1);
        w.CreateBill(w.ClinicA, 0, Kit.Line(w.BrandId, "L1", 5, 10), Kit.Line(w.BrandId, "L1", 5, 10, expiry: later));
        Assert.True(w.Adjust(w.ClinicA, "Loss", 2, "L1", expiry: later).IsSuccess);
        Assert.Equal(5, w.Stocks().Single(s => s.Expiry == StockWorld.Expiry).Quantity);
        Assert.Equal(3, w.Stocks().Single(s => s.Expiry == later).Quantity);
        w.Clean("after the loss");
    }

    // ------------------------------------------------------------------ 8. new drift is refused, old drift never blocks work

    /// <summary>Runs with production's setting: the absolute check only logs.</summary>
    private static void AsInProduction(Action work)
    {
        bool was = InventoryTransactionService.StrictInvariants;
        InventoryTransactionService.StrictInvariants = false;
        try { work(); } finally { InventoryTransactionService.StrictInvariants = was; }
    }

    // must keep working: clinic 32 has batches like these; every normal action on them has to succeed
    [Fact]
    public void ABatchThatAlreadyDisagrees_CanStillBeGivenUngivenSoldAdjustedAndEdited()
    {
        using var w = new StockWorld();
        var (_, bill) = w.CreateBill(w.ClinicA, 0, Kit.Line(w.BrandId, "L1", 10, 10));
        int id = w.Stocks().Single().Id;
        AddDrift(w, id, 15);
        AsInProduction(() =>
        {
            Assert.True(w.GiveDose1().IsSuccess);
            Assert.True(w.UngiveDose1().IsSuccess);
            Assert.True(w.Sell(w.ClinicA, Kit.SaleItem(w.BrandId, "L1", 2)).IsSuccess);
            Assert.True(w.Adjust(w.ClinicA, "Loss", 1, "L1").IsSuccess);
            Assert.True(w.EditBill(bill, w.ClinicA, 0, Kit.Line(w.BrandId, "L1", 12, 10)).IsSuccess);
            Assert.True(w.Transfer(w.ClinicA, w.ClinicB, Kit.XItem(w.BrandId, "L1", 1)).IsSuccess);
            using (var db = w.NewContext())
                Assert.True(Result.Of(w.Bills(db).SplitConsumed(bill, id).GetAwaiter().GetResult()).IsSuccess);
        });
        var s = w.Stocks().Single(x => x.Id == id);
        Assert.Equal(8, s.Quantity);
        Assert.Equal(8 + 15, w.Ledger().Where(t => t.StockId == id).Sum(t => t.QuantityDelta));   // the old difference is untouched
    }

    // A second writer (old code, a hand-made row) changes the ledger in the same request: refused in production too.
    [Fact]
    public void NewDrift_IsRefusedEvenWhenTheAbsoluteCheckOnlyLogs()
    {
        using var w = new StockWorld();
        w.CreateBill(w.ClinicA, 0, Kit.Line(w.BrandId, "L1", 10, 10));
        AsInProduction(() =>
        {
            using var db = w.NewContext();
            db.BypassInventoryWriterCheck = true;
            var svc = new InventoryTransactionService(db);
            var ba = db.BrandAmounts.Single(b => b.BrandId == w.BrandId && b.ClinicId == w.ClinicA);
            svc.AdministerSync(ba, w.ClinicA, 9001, StockWorld.Today, null, true, "NORMAL", out var stockId);
            db.InventoryTransactions.Add(new InventoryTransaction { DoctorId = w.DoctorId, ClinicId = w.ClinicA, BrandId = w.BrandId,
                StockId = stockId, QuantityDelta = 13, SourceType = InventoryTransactionType.AdjustIncrease, SourceId = 7915, EventDate = StockWorld.Today });
            Assert.Throws<InventoryInvariantException>(() => svc.SaveAndAssert());
        });
    }

    [Fact]
    public void DeletingABatchOrALedgerRow_IsCaughtByTheSingleWriterCheck()
    {
        using var w = new StockWorld();
        w.PostBill(w.ClinicA, 5, 10);
        using (var db = w.NewContext())
        {
            db.InventoryTransactions.Remove(db.InventoryTransactions.First());
            Assert.Throws<InventoryInvariantException>(() => { db.SaveChanges(); });
        }
        using (var db = w.NewContext())
        {
            db.Stocks.Remove(db.Stocks.First());
            Assert.Throws<InventoryInvariantException>(() => { db.SaveChanges(); });
        }
    }

    // ------------------------------------------------------------------ 9. two gives of one child run one after the other

    [Fact]
    public void AGiveWaitsForAnotherStockActionOnTheSameChild()
    {
        using var w = new StockWorld();
        w.PostBill(w.ClinicA, 5, 10);
        Task<bool> give;
        lock (DoctorUngive.LockFor(w.ChildId))
        {
            give = Task.Run(() => w.GiveDose1().IsSuccess);
            Assert.False(give.Wait(700), "the give did not wait for the child's lock");
        }
        Assert.True(give.Wait(10000));
        Assert.True(give.Result);
        w.Clean("after the queued give");
    }

    // ------------------------------------------------------------------ 10. what was done to the patient is always recorded

    /// <summary>A second writer the code does not know about: changes each new ledger row of this type (as a hand edit would).</summary>
    private static void RogueWriter(StockWorld w, InventoryTransactionType on)
    {
        using var db = w.NewContext();
        db.Database.ExecuteSqlRaw("CREATE TRIGGER rogue AFTER INSERT ON inventorytransactions WHEN NEW.SourceType = " + (int)on +
            " BEGIN UPDATE inventorytransactions SET QuantityDelta = QuantityDelta - 1 WHERE Id = NEW.Id; END");
    }

    [Fact]
    public void WhenStockDisagreesDuringAGiveOrUngive_TheDoseIsSavedAndTheProblemReported()
    {
        foreach (var type in new[] { InventoryTransactionType.Administer, InventoryTransactionType.Unadminister })
        {
            using var w = new StockWorld();
            w.PostBill(w.ClinicA, 5, 10);
            RogueWriter(w, type);
            var reported = new List<string>();
            var was = InventoryTransactionService.OnInvariantViolation;
            InventoryTransactionService.OnInvariantViolation = reported.Add;
            try
            {
                AsInProduction(() =>
                {
                    Assert.True(w.GiveDose1().IsSuccess);
                    using (var db = w.NewContext()) Assert.True(db.Schedules.Single(s => s.Id == w.Schedule1Id).IsDone);
                    Assert.True(w.UngiveDose1().IsSuccess);
                    using (var db = w.NewContext()) Assert.False(db.Schedules.Single(s => s.Id == w.Schedule1Id).IsDone);
                });
            }
            finally { InventoryTransactionService.OnInvariantViolation = was; }
            Assert.Contains(reported, m => m.Contains("NEW"));
        }
    }

    // A sale is only a stock document: it is refused and leaves nothing behind.
    [Fact]
    public void WhenStockDisagreesDuringASale_TheSaleIsRefusedAndNothingChanges()
    {
        using var w = new StockWorld();
        w.PostBill(w.ClinicA, 5, 10);
        RogueWriter(w, InventoryTransactionType.DirectSale);
        var before = w.Snapshot();
        AsInProduction(() => Assert.False(w.Sell(w.ClinicA, Kit.SaleItem(w.BrandId, "L1", 2)).IsSuccess));
        Assert.Equal(before, w.Snapshot());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ungive_IsNotRefused_WhenTheCounterRowIsMissing(bool bulk)
    {
        using var w = new StockWorld();
        w.PostBill(w.ClinicA, 5, 10);
        Assert.True(w.GiveDose1().IsSuccess);
        using (var db = w.NewContext()) db.Database.ExecuteSqlRaw("DELETE FROM brandamounts WHERE ClinicId = " + w.ClinicA);
        var r = bulk ? w.BulkUngive(w.Schedule1Id, w.BrandId, true, w.Schedule1Id) : w.UngiveDose1();
        Assert.True(r.IsSuccess, r.Message);
        Assert.Equal(5, w.Shelf(w.ClinicA));
        Assert.Equal(5, w.BaQty(w.ClinicA));
        w.Clean("ungive with no counter row");
    }

    // ------------------------------------------------------------------ 11. the stock reset date and the reports

    [Fact]
    public void ABillDatedBeforeTheStockReset_ReachesTheShelfAndTheReportAlike()
    {
        using var w = new StockWorld();
        SetPeriodStart(w, StockWorld.Today.AddDays(-5));
        int bill = w.PostBill(w.ClinicA, 10, 10, date: StockWorld.Today.AddDays(-20));
        Assert.Equal(10, w.Shelf(w.ClinicA));
        Assert.Equal(10, Position(w, StockWorld.Today.AddDays(-5), StockWorld.Today).Closing);
        using (var db = w.NewContext()) Assert.Equal(StockWorld.Today.AddDays(-20), db.Bills.Single().BillDate);   // the bill keeps its own date

        Assert.True(w.ReverseBill(bill).IsSuccess);
        Assert.Equal(0, w.Shelf(w.ClinicA));
        Assert.Equal(0, w.Ledger().Where(t => t.EventDate >= StockWorld.Today.AddDays(-5)).Sum(t => t.QuantityDelta));
    }

    // must keep working: a bill received before the reset is outside the reports, and so is taking it back
    [Fact]
    public void ReversingABillReceivedBeforeTheReset_DoesNotPushTheReportBelowTheShelf()
    {
        using var w = new StockWorld();
        int bill = w.PostBill(w.ClinicA, 10, 10, date: StockWorld.Today.AddDays(-20));
        SetPeriodStart(w, StockWorld.Today.AddDays(-5));
        Assert.True(w.ReverseBill(bill).IsSuccess);
        Assert.Equal(0, w.Shelf(w.ClinicA));
        Assert.Equal(0, w.Ledger().Where(t => t.EventDate >= StockWorld.Today.AddDays(-5)).Sum(t => t.QuantityDelta));
        w.Clean("after reversing an old bill");
    }

    [Fact]
    public void DeletedPatientList_LeavesOutDosesFromBeforeTheReset()
    {
        using var w = new StockWorld();
        var day = StockWorld.Today.AddDays(-3);
        w.PostBill(w.ClinicA, 5, 10, date: day);
        Assert.True(w.Give(w.Schedule1Id, w.ChildId, (int)w.Dose1Id, date: day, reRecord: false).IsSuccess);
        SetPeriodStart(w, StockWorld.Today);
        long id = w.Schedule1Id;
        Seed(w, db => db.Schedules.Remove(db.Schedules.Single(s => s.Id == id)));
        using (var db = w.NewContext())
            Assert.Empty(Unwrap<System.Collections.IEnumerable>(Cash(db).StockUsedByDeletedPatients(w.DoctorId), "ResponseData").Cast<object>());
        using (var db = w.NewContext())
            Assert.False(Result.Of(Cash(db).RestoreOrphanStock(w.DoctorId, id)).IsSuccess);
        Assert.Equal(4, w.Shelf(w.ClinicA));
    }

    [Fact]
    public void OpeningBalance_KeepsTheReconcileFlag_WhileDosesStillWaitForABatch()
    {
        using var w = new StockWorld();
        Assert.True(w.GiveDose1().IsSuccess);                       // no stock: recorded as waiting for a batch
        SetPeriodStart(w, StockWorld.Today);
        using (var db = w.NewContext())
        {
            var r = new StockController(db, new InventoryTransactionService(db)).PostOpeningBalance(new OpeningBalanceDTO
            {
                DoctorId = w.DoctorId, ClinicId = w.ClinicA,
                Lines = { new OpeningBalanceLine { BrandId = w.BrandId, Quantity = 3, UnitCost = 8, BatchLot = "OB", Expiry = StockWorld.Expiry } }
            }).GetAwaiter().GetResult();
            Assert.True(Result.Of(r).IsSuccess);
        }
        using var chk = w.NewContext();
        Assert.True(chk.BrandAmounts.Single(b => b.BrandId == w.BrandId && b.ClinicId == w.ClinicA).NeedsReconcile);
    }

    // the pages now send an id: a repeated opening balance after a lost reply posts once
    [Fact]
    public void OpeningBalance_SameRequestIdTwice_PostsOnce()
    {
        using var w = new StockWorld();
        SetPeriodStart(w, StockWorld.Today);
        for (int i = 0; i < 2; i++)
        {
            using var db = w.NewContext();
            Assert.True(Result.Of(new StockController(db, new InventoryTransactionService(db)).PostOpeningBalance(new OpeningBalanceDTO
            {
                DoctorId = w.DoctorId, ClinicId = w.ClinicA, ClientRequestId = "ob-1",
                Lines = { new OpeningBalanceLine { BrandId = w.BrandId, Quantity = 12, UnitCost = 8, BatchLot = "OB", Expiry = StockWorld.Expiry } }
            }).GetAwaiter().GetResult()).IsSuccess);
        }
        Assert.Equal(12, w.Shelf(w.ClinicA));
        w.Clean("after a repeated opening balance");
    }

    // ------------------------------------------------------------------ owner decision 2026-12-31: at most 5,000 units on one line

    [Theory]
    [InlineData(5000, true)]
    [InlineData(5001, false)]
    [InlineData(int.MaxValue, false)]
    public void NoStockFormTakesMoreThanTheLimitOnOneLine(int qty, bool allowed)
    {
        using var w = new StockWorld();
        SetPeriodStart(w, StockWorld.Today);
        Assert.Equal(allowed, w.Adjust(w.ClinicA, "Increase", qty, "ADJ").IsSuccess);
        using (var db = w.NewContext())
            Assert.Equal(allowed, Result.Of(new StockController(db, new InventoryTransactionService(db)).PostOpeningBalance(new OpeningBalanceDTO
            {
                DoctorId = w.DoctorId, ClinicId = w.ClinicA,
                Lines = { new OpeningBalanceLine { BrandId = w.BrandId, Quantity = 3, UnitCost = 8, BatchLot = "OK", Expiry = StockWorld.Expiry },
                          new OpeningBalanceLine { BrandId = w.BrandId, Quantity = qty, UnitCost = 8, BatchLot = "OB", Expiry = StockWorld.Expiry } }
            }).GetAwaiter().GetResult()).IsSuccess);
        var (created, bill) = w.CreateBill(w.ClinicA, 0, Kit.Line(w.BrandId, "B1", qty, 10));
        Assert.Equal(allowed, created.IsSuccess);
        if (!allowed)
        {
            Assert.Contains("5000", created.Message);
            Assert.Equal(0, w.Shelf(w.ClinicA));                            // nothing at all was saved, not even the good line
            (_, bill) = w.CreateBill(w.ClinicA, 0, Kit.Line(w.BrandId, "B1", 10, 10));
        }
        Assert.Equal(allowed, w.EditBill(bill, w.ClinicA, 0, Kit.Line(w.BrandId, "B1", qty, 10)).IsSuccess);
        if (allowed)
        {
            Assert.True(w.Sell(w.ClinicA, Kit.SaleItem(w.BrandId, "B1", qty)).IsSuccess);
            Assert.True(w.Transfer(w.ClinicA, w.ClinicB, Kit.XItem(w.BrandId, "ADJ", qty)).IsSuccess);
        }
        else
        {
            Assert.Contains("5000", w.Sell(w.ClinicA, Kit.SaleItem(w.BrandId, "B1", qty)).Message);
            Assert.Contains("5000", w.Transfer(w.ClinicA, w.ClinicB, Kit.XItem(w.BrandId, "B1", qty)).Message);
            Assert.Contains("5000", w.Adjust(w.ClinicA, "Loss", qty, "B1").Message);
        }
        w.Clean("after entries at the limit");
    }

    [Fact]
    public void ABillLineAlreadyOverTheLimit_DoesNotBlockTheRestOfTheBill()
    {
        using var w = new StockWorld();
        var (_, bill) = w.CreateBill(w.ClinicA, 0, Kit.Line(w.BrandId, "OLD", 10, 10));
        Seed(w, db =>
        {
            var s = db.Stocks.Single(); s.Quantity = s.OriginalQuantity = 6000;
            db.BrandAmounts.Single(b => b.BrandId == w.BrandId && b.ClinicId == w.ClinicA).Quantity = 6000;
            db.InventoryTransactions.Single().QuantityDelta = 6000;
        });
        Assert.True(w.EditBill(bill, w.ClinicA, 0, Kit.Line(w.BrandId, "OLD", 6000, 11), Kit.Line(w.BrandId, "NEW", 5, 10)).IsSuccess);
        Assert.False(w.EditBill(bill, w.ClinicA, 0, Kit.Line(w.BrandId, "OLD", 6001, 11), Kit.Line(w.BrandId, "NEW", 5, 10)).IsSuccess);
        Assert.Equal(6005, w.Shelf(w.ClinicA));
    }

    // ------------------------------------------------------------------ after the stock repair of 2026-12-31

    /// <summary>An old give on no batch (history -1, shelf untouched). The repair offsets it; a later ungive must not add a unit again.</summary>
    [Theory]
    [InlineData(false, false, 1)]      // not repaired: the ungive itself offsets it
    [InlineData(true, false, 0)]       // repaired: already offset
    [InlineData(true, true, 1)]        // repair undone: as before
    public void UngivingANoBatchGive_KeepsTheHistoryAtZero(bool repaired, bool undone, int ungiveDelta)
    {
        using var w = new StockWorld();
        Assert.True(w.GiveDose1().IsSuccess);
        Seed(w, db =>
        {
            db.UnbatchedUses.RemoveRange(db.UnbatchedUses);
            db.InventoryTransactions.RemoveRange(db.InventoryTransactions);
            db.SaveChanges();
            InventoryTransaction Add(InventoryTransactionType type, long source, int delta, string reason)
            {
                var t = new InventoryTransaction { DoctorId = w.DoctorId, ClinicId = w.ClinicA, BrandId = w.BrandId, QuantityDelta = delta,
                    SourceType = type, SourceId = source, EventDate = StockWorld.Today, ConsumesStock = true, DecisionReason = reason };
                db.InventoryTransactions.Add(t); db.SaveChanges(); return t;
            }
            var give = Add(InventoryTransactionType.Administer, w.Schedule1Id, -1, "NORMAL");
            if (!repaired) return;
            var fix = Add(InventoryTransactionType.MigrationCorrection, give.Id, 1, "REPAIR_NO_BATCH");
            if (undone) Add(InventoryTransactionType.MigrationCorrection, fix.Id, -1, "REPAIR_UNDO");
        });
        Assert.True(w.UngiveDose1().IsSuccess);
        using var chk = w.NewContext();
        Assert.Equal(ungiveDelta, chk.InventoryTransactions.Single(t => t.SourceType == InventoryTransactionType.Unadminister).QuantityDelta);
        Assert.Equal(0, chk.InventoryTransactions.Sum(t => t.QuantityDelta));
        Assert.Equal(0, w.Shelf(w.ClinicA));
        Assert.False(chk.Schedules.Single(x => x.Id == w.Schedule1Id).IsDone);
    }
}
