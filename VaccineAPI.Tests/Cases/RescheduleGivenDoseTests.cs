using Microsoft.EntityFrameworkCore;
using VaccineAPI.Models;
using VaccineAPI.ModelDTO;
using VaccineAPI.Services;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases;

/// <summary>
/// Moving a visit forward must never change a later dose that is already given: its date is history,
/// not a plan (SCHEDULE_MINAGE_FLOOR_SPEC.md, Phase 1b guard). The dose after it is spaced from the
/// day it was really given. Child is 20 months old; chain gaps are 28 days, 28 days, 6 months.
/// </summary>
public class RescheduleGivenDoseTests
{
    private static readonly DateTime Today = StockWorld.Today;
    private static readonly DateTime Dob = Today.AddMonths(-20);

    private sealed record Row(DateTime Date, DateTime? Given = null);

    // One schedule row per dose; returns the schedule ids in dose order.
    private static (long ChildId, long[] Sch) Seed(StockWorld w, bool flagOn, int? dose3MinGap, params Row[] rows)
    {
        FeatureFlags.ResetCache();
        using var db = w.NewContext();
        if (flagOn) db.FeatureFlags.Add(new FeatureFlag { FlagKey = MinAgeFloor.Flag, IsOn = true });
        var parent = new User { MobileNumber = "32" + Guid.NewGuid().ToString("N")[..8], Password = "x", UserType = "PARENT", CountryCode = "92" };
        db.Users.Add(parent); db.SaveChanges();
        var child = new Child { Name = "GivenKid", ClinicId = w.ClinicA, UserId = parent.Id, DOB = Dob, Type = "regular" };
        db.Childs.Add(child); db.SaveChanges();
        var v = new Vaccine { Name = "PneumoLike", Validity = 12 };
        db.Vaccines.Add(v); db.SaveChanges();
        var doses = new[]
        {
            new Dose { Name = "GK 1", VaccineId = v.Id, DoseOrder = 1, MinAge = 42 },
            new Dose { Name = "GK 2", VaccineId = v.Id, DoseOrder = 2, MinAge = 70, MinGap = 28 },
            new Dose { Name = "GK 3", VaccineId = v.Id, DoseOrder = 3, MinAge = 98, MinGap = dose3MinGap },
            new Dose { Name = "GK 4", VaccineId = v.Id, DoseOrder = 4, MinAge = 3001, MinGap = 406 },
        };
        db.Doses.AddRange(doses); db.SaveChanges();
        var s = rows.Select((r, i) => new Schedule
        {
            ChildId = child.Id, DoseId = doses[i].Id, Date = r.Date, IsDone = r.Given.HasValue, GivenDate = r.Given,
        }).ToArray();
        db.Schedules.AddRange(s); db.SaveChanges();
        return (child.Id, s.Select(x => x.Id).ToArray());
    }

    private static Response<ScheduleDTO> Move(StockWorld w, long childId, long scheduleId, DateTime to, bool bulk)
    {
        FeatureFlags.ResetCache();
        using var db = w.NewContext();
        var dto = new ScheduleDTO { Id = scheduleId, ChildId = childId, Date = to };
        return bulk ? w.Schedules(db).BulkReschedule(dto) : w.Schedules(db).Reschedule(dto);
    }

    private static Schedule Get(StockWorld w, long id)
    {
        using var db = w.NewContext();
        return db.Schedules.AsNoTracking().Single(x => x.Id == id);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void LaterDoseAlreadyGiven_KeepsItsDate(bool bulk, bool flagOn)
    {
        using var w = new StockWorld();
        var given4 = Today.AddDays(-30);
        var (child, sch) = Seed(w, flagOn, 28,
            new Row(Dob.AddDays(42), Dob.AddDays(42)), new Row(Dob.AddDays(70), Dob.AddDays(70)),
            new Row(Today), new Row(given4, given4));

        var r = Move(w, child, sch[2], Today.AddDays(7), bulk);

        Assert.True(r.IsSuccess, r.Message);
        Assert.Equal(Today.AddDays(7), Get(w, sch[2]).Date.Date);
        var dose4 = Get(w, sch[3]);
        Assert.Equal(given4, dose4.Date.Date);
        Assert.Equal(given4, dose4.GivenDate!.Value.Date);
        Assert.True(dose4.IsDone);
        using var db = w.NewContext();
        Assert.Empty(db.ScheduleMinAgeFloorLogs.AsNoTracking().ToList());
    }

    [Theory]
    [InlineData(28)]
    [InlineData(null)]   // no gap rule on the given dose: still spaced from the real given date
    public void DoseAfterAGivenDose_IsSpacedFromTheRealGivenDate(int? dose3MinGap)
    {
        using var w = new StockWorld();
        var given3 = Today.AddDays(-10);
        var (child, sch) = Seed(w, false, dose3MinGap,
            new Row(Dob.AddDays(42), Dob.AddDays(42)), new Row(Today),
            new Row(Today.AddDays(-60), given3), new Row(Today.AddDays(20)));

        var r = Move(w, child, sch[1], Today.AddDays(7), bulk: true);

        Assert.True(r.IsSuccess, r.Message);
        Assert.Equal(Today.AddDays(-60), Get(w, sch[2]).Date.Date);
        Assert.Equal(given3.AddMonths(6), Get(w, sch[3]).Date.Date);
    }

    [Fact]
    public void LaterDoseNotGiven_StillMovesToTheGap()
    {
        using var w = new StockWorld();
        var (child, sch) = Seed(w, false, 28,
            new Row(Dob.AddDays(42), Dob.AddDays(42)), new Row(Dob.AddDays(70), Dob.AddDays(70)),
            new Row(Today), new Row(Today.AddMonths(1)));

        var r = Move(w, child, sch[2], Today.AddDays(7), bulk: true);

        Assert.True(r.IsSuccess, r.Message);
        Assert.Equal(Today.AddDays(7).AddMonths(6), Get(w, sch[3]).Date.Date);
    }
}
