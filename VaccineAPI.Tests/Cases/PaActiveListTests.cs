using Microsoft.Extensions.Configuration;
using VaccineAPI.Controllers;
using VaccineAPI.Models;
using VaccineAPI.Services;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases;

/// <summary>
/// GET PAAssignment/active/{doctorId} decides which date groups show "With PA" on the patient page. Once the
/// doctor has confirmed the cash the PA owes nothing, so the visit must not be listed, closed or not.
/// </summary>
public class PaActiveListTests
{
    private static long Add(StockWorld w, Action<PAAssignment> set)
    {
        using var db = w.NewContext();
        var a = new PAAssignment { DoctorId = w.DoctorId, ClinicId = w.ClinicA, ChildId = 501, PersonalAssistantId = 601, AssignedAt = DateTime.UtcNow.AddDays(-30) };
        set(a);
        db.PAAssignments.Add(a); db.SaveChanges();
        return a.Id;
    }

    private static List<long> Active(StockWorld w)
    {
        using var db = w.NewContext();
        var ctl = new PAAssignmentController(db, new InventoryTransactionService(db), new ConfigurationBuilder().Build());
        var r = ctl.GetActiveForDoctor(w.DoctorId).GetAwaiter().GetResult();
        Assert.True(Result.Of(r).IsSuccess);
        return ((System.Collections.IEnumerable)Result.Prop(r, "ResponseData")!).Cast<object>()
            .Select(x => (long)x.GetType().GetProperty("AssignmentId")!.GetValue(x)!).ToList();
    }

    [Fact]
    public void Cash_confirmed_but_never_closed_is_not_with_the_PA()
    {
        using var w = new StockWorld();
        var stuck = Add(w, a => { a.IsCashConfirmedByDoctor = true; a.CashConfirmedAt = DateTime.UtcNow.AddDays(-20); });
        var stuckHandedOver = Add(w, a => { a.IsCashConfirmedByDoctor = true; a.AssignmentStatus = "PendingHandover"; });
        var list = Active(w);
        Assert.DoesNotContain(stuck, list);
        Assert.DoesNotContain(stuckHandedOver, list);
    }

    [Fact]
    public void Open_visits_stay_listed_until_the_doctor_confirms()
    {
        using var w = new StockWorld();
        var open = Add(w, a => { });
        var handedOver = Add(w, a => a.AssignmentStatus = "PendingHandover");
        var closed = Add(w, a => { a.IsCompleted = true; });
        var cancelled = Add(w, a => { a.IsCancelled = true; });
        var list = Active(w);
        Assert.Contains(open, list);
        Assert.Contains(handedOver, list);
        Assert.DoesNotContain(closed, list);
        Assert.DoesNotContain(cancelled, list);
    }
}
