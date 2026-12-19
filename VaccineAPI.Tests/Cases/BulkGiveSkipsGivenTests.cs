using Microsoft.EntityFrameworkCore;
using VaccineAPI.ModelDTO;
using VaccineAPI.Models;
using VaccineAPI.Services;
using VaccineAPI.Tests.Infrastructure;
using Xunit;
using static VaccineAPI.Tests.Infrastructure.Kit;

namespace VaccineAPI.Tests.Cases;

/// A bulk give (update-bulk-injection, IsDone=true) gives only the doses of the date that are
/// still due. A dose already given on that date keeps everything it had: given date, DoneAt,
/// who gave it, who collected the cash, payment mode/service/approval, growth, brand, batch, stock.
public class BulkGiveSkipsGivenTests
{
    static Schedule Sch(StockWorld w, long id) { using var db = w.NewContext(); return db.Schedules.AsNoTracking().Single(s => s.Id == id); }

    static (long child, long[] ss) Visit(StockWorld w)
    {
        var (c, s1) = w.AddChild();
        var s2 = w.AddOneDoseVaccine(c, "BV1").schedule;
        return (c, new[] { s1, s2 });
    }

    /// Give the first dose alone, then give it a recorded history (given yesterday, paid online, approved).
    static Schedule GiveFirstWithHistory(StockWorld w, long c, long s1)
    {
        Assert.True(w.Give(s1, c, (int)w.Dose1Id).IsSuccess);
        using (var db = w.NewContext())
        {
            var s = db.Schedules.Single(x => x.Id == s1);
            s.GivenDate = StockWorld.Today.AddDays(-1);
            s.DoneAt = new DateTime(2026, 1, 5, 5, 30, 0, DateTimeKind.Utc);
            s.PaymentMode = "Online"; s.OnlineService = "JazzCash"; s.IsPaymentApproved = true;
            s.Weight = 9.2f; s.GivenByPaId = 777; s.PaymentCollectorPaId = 777;
            db.SaveChanges();
        }
        return Sch(w, s1);
    }

    static Response<ScheduleDTO> Bulk(StockWorld w, long anyId, long brand, float? weight, params long[] ids)
    {
        using var db = w.NewContext();
        var dto = new ScheduleDTO { Id = anyId, DoctorId = w.DoctorId, IsDone = true, GivenDate = StockWorld.Today, Date = StockWorld.Today,
            ConfirmUnbatchedGive = true, IsPAApprove = true, PaymentMode = "Cash", Weight = weight };
        foreach (var id in ids) dto.ScheduleBrands.Add(new ScheduleBrandDTO { ScheduleId = (int)id, BrandId = brand });
        return w.Schedules(db).UpdateBulkInjection(dto);
    }

    static void AssertUnchanged(Schedule before, Schedule after)
    {
        Assert.True(after.IsDone);
        Assert.Equal(before.GivenDate, after.GivenDate);
        Assert.Equal(before.DoneAt, after.DoneAt);
        Assert.Equal(before.PaymentMode, after.PaymentMode);
        Assert.Equal(before.OnlineService, after.OnlineService);
        Assert.Equal(before.IsPaymentApproved, after.IsPaymentApproved);
        Assert.Equal(before.GivenByPaId, after.GivenByPaId);
        Assert.Equal(before.PaymentCollectorPaId, after.PaymentCollectorPaId);
        Assert.Equal(before.Weight, after.Weight);
        Assert.Equal(before.BrandId, after.BrandId);
        Assert.Equal(before.Lot, after.Lot);
        Assert.Equal(before.Expiry, after.Expiry);
        Assert.Equal(before.StockId, after.StockId);
    }

    [Fact]
    public void BulkGiveOfTheRest_LeavesTheAlreadyGivenDoseExactlyAsItWas()
    {
        using var w = new StockWorld();
        w.PostBill(w.ClinicA, 5, 10);
        var (c, ss) = Visit(w);
        var before = GiveFirstWithHistory(w, c, ss[0]);
        Assert.Equal(4, w.Shelf(w.ClinicA));

        // The web sends a brand row for the given dose too; the PA app does not. Both must be ignored.
        var r = Bulk(w, ss[0], w.BrandId, 9.6f, ss[0], ss[1]);
        Assert.True(r.IsSuccess, r.Message);

        AssertUnchanged(before, Sch(w, ss[0]));
        var rest = Sch(w, ss[1]);
        Assert.True(rest.IsDone);
        Assert.Equal(StockWorld.Today.Date, rest.GivenDate);
        Assert.Equal(9.6f, rest.Weight);
        Assert.Equal(3, w.Shelf(w.ClinicA));                                    // one more unit, for the new dose only
        Assert.Equal(2, w.Ledger(InventoryTransactionType.Administer).Count);
        w.Clean("bulk give of the rest");
    }

    [Fact]
    public void BulkGive_WithADifferentBrandForTheGivenDose_DoesNotSwapItsBrandOrStock()
    {
        using var w = new StockWorld();
        long y = w.AddBrand("BRANDY");
        w.PostBill(w.ClinicA, 5, 10);
        Assert.True(w.CreateBill(w.ClinicA, 0, Line(y, "Y1", 4, 10)).o.IsSuccess);
        var (c, ss) = Visit(w);
        var before = GiveFirstWithHistory(w, c, ss[0]);

        var r = Bulk(w, ss[0], y, null, ss[0], ss[1]);
        Assert.True(r.IsSuccess, r.Message);

        AssertUnchanged(before, Sch(w, ss[0]));
        Assert.Equal(4, w.Shelf(w.ClinicA));                                    // old brand: not put back
        Assert.Equal(3, w.Shelf(w.ClinicA, y));                                 // new brand: only the new dose
        Assert.Equal(y, Sch(w, ss[1]).BrandId);
        Assert.Empty(w.Ledger(InventoryTransactionType.Unadminister));
        w.Clean("different brand for the given dose");
    }

    [Fact]
    public void BulkGive_WhenEveryDoseIsAlreadyGiven_SucceedsAndChangesNothing()
    {
        using var w = new StockWorld();
        w.PostBill(w.ClinicA, 5, 10);
        var (c, ss) = Visit(w);
        Assert.True(w.BulkGive(ss[0], w.BrandId, ss).IsSuccess);
        var b0 = Sch(w, ss[0]); var b1 = Sch(w, ss[1]);
        var ledger = w.Ledger().Count;

        var again = Bulk(w, ss[0], w.BrandId, 10.1f, ss);                       // double submit / stale page
        Assert.True(again.IsSuccess, again.Message);

        AssertUnchanged(b0, Sch(w, ss[0]));
        AssertUnchanged(b1, Sch(w, ss[1]));
        Assert.Equal(ledger, w.Ledger().Count);
        Assert.Equal(3, w.Shelf(w.ClinicA));
        w.Clean("bulk give twice");
    }

    [Fact]
    public void BulkUngive_StillUngivesEveryGivenDoseOfTheDate()
    {
        using var w = new StockWorld();
        w.PostBill(w.ClinicA, 5, 10);
        var (c, ss) = Visit(w);
        Assert.True(w.Give(ss[0], c, (int)w.Dose1Id).IsSuccess);
        Assert.True(Bulk(w, ss[0], w.BrandId, null, ss).IsSuccess);
        Assert.Equal(3, w.Shelf(w.ClinicA));

        var u = w.BulkUngive(ss[0], w.BrandId, true, ss);
        Assert.True(u.IsSuccess, u.Message);
        Assert.False(Sch(w, ss[0]).IsDone); Assert.False(Sch(w, ss[1]).IsDone);
        Assert.Equal(5, w.Shelf(w.ClinicA));
        w.Clean("bulk ungive after mixed give");
    }
}
