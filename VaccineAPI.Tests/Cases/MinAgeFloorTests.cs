using Microsoft.EntityFrameworkCore;
using VaccineAPI.Models;
using VaccineAPI.ModelDTO;
using VaccineAPI.Services;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases;

/// <summary>
/// SCHEDULE_MINAGE_FLOOR_SPEC.md. Pneumococcal-like chain: dose 3 (MinAge 98 days, MinGap 28) and
/// dose 4 (MinAge 3001 = 1 year, MinGap 406 = 6 months). Child is 5 months old, so dose 3 given today
/// puts the gap date (today + 6 months) before the 1st birthday (DOB + 1 year = today + 7 months).
/// </summary>
public class MinAgeFloorTests
{
    private static readonly DateTime Today = StockWorld.Today;
    private static readonly DateTime Dob = Today.AddMonths(-5);

    private sealed class Fx { public long ChildId; public long[] Dose = new long[4]; public long[] Sch = new long[4]; }

    private static Fx Seed(StockWorld w, DateTime dose4Date, string type = "", bool flagOn = false, int? dose4MinGap = 406)
    {
        FeatureFlags.ResetCache();
        using var db = w.NewContext();
        if (flagOn) db.FeatureFlags.Add(new FeatureFlag { FlagKey = MinAgeFloor.Flag, IsOn = true });
        var parent = new User { MobileNumber = "31" + Guid.NewGuid().ToString("N")[..8], Password = "x", UserType = "PARENT", CountryCode = "92" };
        db.Users.Add(parent); db.SaveChanges();
        var child = new Child { Name = "FloorKid", ClinicId = w.ClinicA, UserId = parent.Id, DOB = Dob, Type = type };
        db.Childs.Add(child); db.SaveChanges();
        var v = new Vaccine { Name = "PneumoLike", Validity = 12 };
        db.Vaccines.Add(v); db.SaveChanges();
        var doses = new[]
        {
            new Dose { Name = "PL 1", VaccineId = v.Id, DoseOrder = 1, MinAge = 42 },
            new Dose { Name = "PL 2", VaccineId = v.Id, DoseOrder = 2, MinAge = 70, MinGap = 28 },
            new Dose { Name = "PL 3", VaccineId = v.Id, DoseOrder = 3, MinAge = 98, MinGap = 28 },
            new Dose { Name = "PL 4", VaccineId = v.Id, DoseOrder = 4, MinAge = 3001, MinGap = dose4MinGap },
        };
        db.Doses.AddRange(doses); db.SaveChanges();
        var s = new[]
        {
            new Schedule { ChildId = child.Id, DoseId = doses[0].Id, Date = Dob.AddDays(42), IsDone = true, GivenDate = Dob.AddDays(42) },
            new Schedule { ChildId = child.Id, DoseId = doses[1].Id, Date = Dob.AddDays(70), IsDone = true, GivenDate = Dob.AddDays(70) },
            new Schedule { ChildId = child.Id, DoseId = doses[2].Id, Date = Today },
            new Schedule { ChildId = child.Id, DoseId = doses[3].Id, Date = dose4Date },
        };
        db.Schedules.AddRange(s); db.SaveChanges();
        return new Fx { ChildId = child.Id, Dose = doses.Select(x => x.Id).ToArray(), Sch = s.Select(x => x.Id).ToArray() };
    }

    private static Response<ScheduleDTO> GiveDose3(StockWorld w, Fx fx)
    {
        FeatureFlags.ResetCache();
        using var db = w.NewContext();
        return w.Schedules(db).Update(new ScheduleDTO
        {
            Id = fx.Sch[2], ChildId = fx.ChildId, DoseId = (int)fx.Dose[2], DoctorId = w.DoctorId,
            IsDone = true, GivenDate = Today, Date = Today, ConfirmUnbatchedGive = true,
        });
    }

    private static DateTime DateOf(StockWorld w, long id)
    {
        using var db = w.NewContext();
        return db.Schedules.AsNoTracking().Single(x => x.Id == id).Date.Date;
    }

    private static List<ScheduleMinAgeFloorLog> Log(StockWorld w)
    {
        using var db = w.NewContext();
        return db.ScheduleMinAgeFloorLogs.AsNoTracking().ToList();
    }

    [Fact]
    public void Give_FlagOff_WritesOldGapDate_AndLogsWhatTheFloorWouldDo()
    {
        using var w = new StockWorld();
        var fx = Seed(w, dose4Date: Today.AddMonths(1));

        var r = GiveDose3(w, fx);

        Assert.True(r.IsSuccess, r.Message);
        Assert.Equal(Today.AddMonths(6), DateOf(w, fx.Sch[3]));
        var log = Assert.Single(Log(w));
        Assert.Equal(("give", "floor", false), (log.Path, log.Kind, log.FlagOn));
        Assert.Equal(Today.AddMonths(6), log.GapDate.Date);
        Assert.Equal(Dob.AddYears(1), log.AgeDate.Date);
        Assert.Equal(Today.AddMonths(6), log.WrittenDate.Date);
    }

    [Fact]
    public void Give_FlagOn_MovesDose4ToFirstBirthday()
    {
        using var w = new StockWorld();
        var fx = Seed(w, dose4Date: Today.AddMonths(1), flagOn: true);

        var r = GiveDose3(w, fx);

        Assert.True(r.IsSuccess, r.Message);
        Assert.Equal(Dob.AddYears(1), DateOf(w, fx.Sch[3]));
        Assert.True(Assert.Single(Log(w)).FlagOn);
    }

    [Fact]
    public void Give_DateAlreadyMeetsGap_IsLeftAlone_EvenIfBelowMinAge()
    {
        using var w = new StockWorld();
        var handSet = Today.AddMonths(6).AddDays(10);   // meets the gap, still before the 1st birthday
        var fx = Seed(w, dose4Date: handSet, flagOn: true);

        var r = GiveDose3(w, fx);

        Assert.True(r.IsSuccess, r.Message);
        Assert.Equal(handSet, DateOf(w, fx.Sch[3]));
        Assert.Equal("between", Assert.Single(Log(w)).Kind);
    }

    [Fact]
    public void Give_GapDateLaterThanMinAge_UnchangedAndNotLogged()
    {
        using var w = new StockWorld();
        var fx = Seed(w, dose4Date: Today.AddMonths(1), flagOn: true);
        using (var db = w.NewContext())
        {   // older child: 1st birthday already passed, the gap date wins
            var c = db.Childs.Single(x => x.Id == fx.ChildId); c.DOB = Today.AddMonths(-11); db.SaveChanges();
        }

        var r = GiveDose3(w, fx);

        Assert.True(r.IsSuccess, r.Message);
        Assert.Equal(Today.AddMonths(6), DateOf(w, fx.Sch[3]));
        Assert.Empty(Log(w));
    }

    [Theory]
    [InlineData("travel")]
    [InlineData("special")]
    public void Give_CustomOrTravelChild_IsNeverFloored(string type)
    {
        using var w = new StockWorld();
        var fx = Seed(w, dose4Date: Today.AddMonths(1), type: type, flagOn: true);

        var r = GiveDose3(w, fx);

        Assert.True(r.IsSuccess, r.Message);
        Assert.Equal(Today.AddMonths(6), DateOf(w, fx.Sch[3]));
        Assert.Empty(Log(w));
    }

    [Fact]
    public void Give_DoseWithNoMinGap_IsNotFloored()
    {
        using var w = new StockWorld();
        var fx = Seed(w, dose4Date: Today.AddMonths(1), flagOn: true, dose4MinGap: null);

        var r = GiveDose3(w, fx);

        Assert.True(r.IsSuccess, r.Message);
        Assert.Equal(Today.AddMonths(1), DateOf(w, fx.Sch[3]));
        Assert.Empty(Log(w));
    }

    [Fact]
    public void ForwardReschedule_FlagOn_FloorsTheFollowingDose()
    {
        using var w = new StockWorld();
        var fx = Seed(w, dose4Date: Today.AddMonths(1), flagOn: true);
        FeatureFlags.ResetCache();

        Response<ScheduleDTO> r;
        using (var db = w.NewContext())
            r = w.Schedules(db).BulkReschedule(new ScheduleDTO { Id = fx.Sch[2], ChildId = fx.ChildId, Date = Today.AddDays(7) });

        Assert.True(r.IsSuccess, r.Message);
        Assert.Equal(Today.AddDays(7), DateOf(w, fx.Sch[2]));
        Assert.Equal(Dob.AddYears(1), DateOf(w, fx.Sch[3]));   // gap date would be dose 3 + 6 months
        Assert.Equal("reschedule", Assert.Single(Log(w)).Path);
    }

    [Fact]
    public void Registration_TemplateBelowMinAge_FlagOffKeepsTemplate_FlagOnLiftsIt()
    {
        using var w = new StockWorld();
        var fx = Seed(w, dose4Date: Today);
        var template = Dob.AddDays(266);   // the 2025 import offset
        using var db = w.NewContext();
        var dose4 = db.Doses.AsNoTracking().Single(x => x.Id == fx.Dose[3]);

        FeatureFlags.ResetCache();
        Assert.Equal(template, MinAgeFloor.ForRegistration(db, fx.ChildId, "", Dob, dose4, template));

        db.FeatureFlags.Add(new FeatureFlag { FlagKey = MinAgeFloor.Flag, IsOn = true }); db.SaveChanges();
        FeatureFlags.ResetCache();
        Assert.Equal(Dob.AddYears(1), MinAgeFloor.ForRegistration(db, fx.ChildId, "regular", Dob, dose4, template));
        Assert.Equal(template, MinAgeFloor.ForRegistration(db, fx.ChildId, "travel", Dob, dose4, template));
        Assert.Equal(Dob.AddYears(2), MinAgeFloor.ForRegistration(db, fx.ChildId, "", Dob, dose4, Dob.AddYears(2)));

        Assert.Equal(2, Log(w).Count(l => l.Path == "register"));
    }
}
