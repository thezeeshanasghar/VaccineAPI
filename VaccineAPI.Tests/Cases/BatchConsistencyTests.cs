using Microsoft.EntityFrameworkCore;
using VaccineAPI.ModelDTO;
using VaccineAPI.Models;
using VaccineAPI.Services;
using VaccineAPI.Tests.Infrastructure;
using Xunit;
using static VaccineAPI.Tests.Infrastructure.Kit;

namespace VaccineAPI.Tests.Cases;

// The batch the operator picked is the batch deducted, the ledger row's batch, the dose's StockId and the
// certificate lot/expiry (Schedule.Lot/Expiry). A picked batch that is not usable is refused, never swapped.
public class BatchConsistencyTests
{
    static readonly DateTime EarlyExp = new DateTime(2030, 1, 1);
    static readonly DateTime LateExp = new DateTime(2035, 1, 1);

    static Schedule Sch(StockWorld w, long id) { using var db = w.NewContext(); return db.Schedules.AsNoTracking().Single(s => s.Id == id); }
    static Stock Batch(StockWorld w, string lot, DateTime? exp = null) =>
        w.Stocks().Single(s => s.BatchLot == lot && (exp == null || s.Expiry == exp));

    static void TwoBatches(StockWorld w, int earlyQty = 5, int lateQty = 5)
    {
        Assert.True(w.CreateBill(w.ClinicA, 0, Line(w.BrandId, "EARLY", earlyQty, 10, expiry: EarlyExp)).o.IsSuccess);
        Assert.True(w.CreateBill(w.ClinicA, 0, Line(w.BrandId, "LATE", lateQty, 10, expiry: LateExp)).o.IsSuccess);
    }

    static Response<ScheduleDTO> SingleGive(StockWorld w, string? lot, DateTime? exp, (long child, long schedule)? other = null)
    {
        using var db = w.NewContext();
        return w.Schedules(db).Update(new ScheduleDTO
        {
            Id = other?.schedule ?? w.Schedule1Id, ChildId = other?.child ?? w.ChildId, DoseId = (int)w.Dose1Id,
            DoctorId = w.DoctorId, IsDone = true, GivenDate = StockWorld.Today, BrandId = w.BrandId, Date = StockWorld.Today,
            ConfirmUnbatchedGive = true, IsPAApprove = true, Lot = lot, Expiry = exp
        });
    }

    static (long child, long[] ss) BulkChild(StockWorld w, int doses)
    {
        var (c, s1) = w.AddChild();
        var list = new List<long> { s1 };
        for (int i = 1; i < doses; i++) list.Add(w.AddOneDoseVaccine(c, "BV" + i).schedule);
        return (c, list.ToArray());
    }

    static Response<ScheduleDTO> BulkGive(StockWorld w, long[] ss, params (string lot, DateTime exp)[] picks)
    {
        using var db = w.NewContext();
        var dto = new ScheduleDTO { Id = ss[0], DoctorId = w.DoctorId, IsDone = true, GivenDate = StockWorld.Today, Date = StockWorld.Today, ConfirmUnbatchedGive = true, IsPAApprove = true };
        for (int i = 0; i < ss.Length; i++)
            dto.ScheduleBrands.Add(new ScheduleBrandDTO { ScheduleId = (int)ss[i], BrandId = w.BrandId, Lot = picks[i].lot, Expiry = picks[i].exp });
        return w.Schedules(db).UpdateBulkInjection(dto);
    }

    // selected == deducted == ledger == dose StockId == certificate lot/expiry
    static void AssertConsistent(StockWorld w, long scheduleId, string lot, DateTime exp)
    {
        var batch = Batch(w, lot, exp);
        var s = Sch(w, scheduleId);
        Assert.Equal(batch.Id, s.StockId);
        Assert.Equal(lot, s.Lot);
        Assert.Equal(exp, s.Expiry);
        var give = w.Ledger(InventoryTransactionType.Administer).Single(t => t.SourceId == scheduleId);
        Assert.Equal(batch.Id, give.StockId);
        Assert.Equal(lot, give.BatchLot);
    }

    // ---------------------------------------------------------------- single
    [Fact]
    public void Single_FefoSuggestedBatch_AllRecordsMatch()
    {
        using var w = new StockWorld(); TwoBatches(w);
        var r = SingleGive(w, "EARLY", EarlyExp); Assert.True(r.IsSuccess, r.Message);
        AssertConsistent(w, w.Schedule1Id, "EARLY", EarlyExp);
        Assert.Equal(4, Batch(w, "EARLY").Quantity); Assert.Equal(5, Batch(w, "LATE").Quantity);
        w.Clean("single fefo");
    }

    [Fact]
    public void Single_ManualLaterBatch_StillAllowed_AllRecordsMatch()
    {
        using var w = new StockWorld(); TwoBatches(w);
        var r = SingleGive(w, "LATE", LateExp); Assert.True(r.IsSuccess, r.Message);
        AssertConsistent(w, w.Schedule1Id, "LATE", LateExp);
        Assert.Equal(5, Batch(w, "EARLY").Quantity); Assert.Equal(4, Batch(w, "LATE").Quantity);
        w.Clean("single manual");
    }

    [Fact]
    public void Single_BlankLot_StillFefo()
    {
        using var w = new StockWorld(); TwoBatches(w);
        var r = SingleGive(w, null, null); Assert.True(r.IsSuccess, r.Message);
        AssertConsistent(w, w.Schedule1Id, "EARLY", EarlyExp);
    }

    // REPRO: the picked batch ran out after the screen loaded (another give took the last vial).
    [Fact]
    public void Single_PickedBatchEmptied_IsRefused_NotSwapped()
    {
        using var w = new StockWorld(); TwoBatches(w, lateQty: 1);
        Assert.True(SingleGive(w, "LATE", LateExp, w.AddChild()).IsSuccess);   // takes the last LATE vial
        var snap = w.Snapshot();
        var r = SingleGive(w, "LATE", LateExp);
        Assert.False(r.IsSuccess);
        Assert.Contains("LATE", r.Message);
        Assert.Equal(snap, w.Snapshot());
        Assert.False(Sch(w, w.Schedule1Id).IsDone);
    }

    // REPRO: same lot text, the picked expiry row is gone, another row of that lot has a different expiry.
    [Fact]
    public void Single_SameLotOtherExpiry_IsRefused_NotSwapped()
    {
        using var w = new StockWorld();
        Assert.True(w.CreateBill(w.ClinicA, 0, Line(w.BrandId, "X", 1, 10, expiry: EarlyExp)).o.IsSuccess);
        Assert.True(w.CreateBill(w.ClinicA, 0, Line(w.BrandId, "X", 5, 10, expiry: LateExp)).o.IsSuccess);
        Assert.True(SingleGive(w, "X", EarlyExp, w.AddChild()).IsSuccess);
        var snap = w.Snapshot();
        var r = SingleGive(w, "X", EarlyExp);
        Assert.False(r.IsSuccess);
        Assert.Equal(snap, w.Snapshot());
    }

    [Fact]
    public void Single_PickedBatchExpired_IsRefused_NeverGiven()
    {
        using var w = new StockWorld();
        Assert.True(w.CreateBill(w.ClinicA, 0, Line(w.BrandId, "OLD", 2, 10, expiry: new DateTime(2020, 1, 1))).o.IsSuccess);
        Assert.True(w.CreateBill(w.ClinicA, 0, Line(w.BrandId, "GOOD", 2, 10, expiry: LateExp)).o.IsSuccess);
        var snap = w.Snapshot();
        Assert.False(SingleGive(w, "OLD", new DateTime(2020, 1, 1)).IsSuccess);
        Assert.Equal(snap, w.Snapshot());
    }

    // REPRO: lot list came from another clinic (stale online clinic on the device).
    [Fact]
    public void Single_PickedBatchAtOtherClinic_IsRefused_NotSwapped()
    {
        using var w = new StockWorld();
        Assert.True(w.CreateBill(w.ClinicA, 0, Line(w.BrandId, "A-LOT", 5, 10, expiry: LateExp)).o.IsSuccess);
        Assert.True(w.CreateBill(w.ClinicB, 0, Line(w.BrandId, "B-LOT", 5, 10, expiry: EarlyExp)).o.IsSuccess);
        var snap = w.Snapshot();
        Assert.False(SingleGive(w, "B-LOT", EarlyExp).IsSuccess);
        Assert.Equal(snap, w.Snapshot());
    }

    // No usable stock at all: unchanged give-at-zero path (recorded unbatched, nothing deducted, no swap).
    [Fact]
    public void Single_NoUsableStock_StillRecordedUnbatched()
    {
        using var w = new StockWorld();
        var r = SingleGive(w, "GONE", LateExp); Assert.True(r.IsSuccess, r.Message);
        var s = Sch(w, w.Schedule1Id);
        Assert.Null(s.StockId); Assert.Equal("", s.Lot ?? "");
        Assert.Empty(w.Ledger(InventoryTransactionType.Administer).Where(t => t.QuantityDelta != 0));
    }

    // ---------------------------------------------------------------- bulk
    [Fact]
    public void Bulk_FefoSuggestedBatch_AllRecordsMatch()
    {
        using var w = new StockWorld(); TwoBatches(w);
        var (_, ss) = BulkChild(w, 2);
        var r = BulkGive(w, ss, ("EARLY", EarlyExp), ("EARLY", EarlyExp)); Assert.True(r.IsSuccess, r.Message);
        foreach (var id in ss) AssertConsistent(w, id, "EARLY", EarlyExp);
        Assert.Equal(3, Batch(w, "EARLY").Quantity); Assert.Equal(5, Batch(w, "LATE").Quantity);
        w.Clean("bulk fefo");
    }

    [Fact]
    public void Bulk_ManualLaterBatch_PerRow_AllRecordsMatch()
    {
        using var w = new StockWorld(); TwoBatches(w);
        var (_, ss) = BulkChild(w, 2);
        var r = BulkGive(w, ss, ("LATE", LateExp), ("EARLY", EarlyExp)); Assert.True(r.IsSuccess, r.Message);
        AssertConsistent(w, ss[0], "LATE", LateExp);
        AssertConsistent(w, ss[1], "EARLY", EarlyExp);
        Assert.Equal(4, Batch(w, "EARLY").Quantity); Assert.Equal(4, Batch(w, "LATE").Quantity);
        w.Clean("bulk manual");
    }

    // REPRO: two rows pick the same batch that holds one vial; the second row was silently moved to FEFO.
    [Fact]
    public void Bulk_TwoRowsOverdrawPickedBatch_WholeBulkRefused_NothingSaved()
    {
        using var w = new StockWorld(); TwoBatches(w, lateQty: 1);
        var (_, ss) = BulkChild(w, 2);
        var snap = w.Snapshot();
        var r = BulkGive(w, ss, ("LATE", LateExp), ("LATE", LateExp));
        Assert.False(r.IsSuccess);
        Assert.Equal(snap, w.Snapshot());
    }

    // ---------------------------------------------------------------- case-twin brands stay separate
    [Fact]
    public void CaseTwinBrands_EachDeductsOnlyItsOwnBatches()
    {
        using var w = new StockWorld();
        var twin = w.AddBrand("brandx");
        Assert.True(w.CreateBill(w.ClinicA, 0, Line(w.BrandId, "MAIN", 5, 10, expiry: LateExp)).o.IsSuccess);
        Assert.True(w.CreateBill(w.ClinicA, 0, Line(twin, "TWIN", 5, 10, expiry: EarlyExp)).o.IsSuccess);
        var r = SingleGive(w, "MAIN", LateExp); Assert.True(r.IsSuccess, r.Message);
        AssertConsistent(w, w.Schedule1Id, "MAIN", LateExp);
        Assert.Equal(5, w.Stocks(twin).Single().Quantity);
    }
}
