using System.Collections.Generic;
using System.Linq;
using VaccineAPI.Models;
using VaccineAPI.Services;
using Xunit;

namespace VaccineAPI.Tests.Cases;

/// <summary>APP_BRAND_RULES R4: the Vaccine.pk parent app hears only about Doctor 1's children.</summary>
public class PushBrandFilterTests
{
    private static List<DeviceToken> Phones() => new()
    {
        new DeviceToken { Id = 1, AppFlavor = "parent-vpk" },
        new DeviceToken { Id = 2, AppFlavor = "parent-vc" },
        new DeviceToken { Id = 3, AppFlavor = "parent" }, // old Capacitor app
    };

    [Fact]
    public void Doctor1Child_GoesToEveryPhone()
        => Assert.Equal(new long[] { 1, 2, 3 }, PushService.ForChildDoctor(Phones(), 1).Select(t => t.Id));

    [Theory]
    [InlineData(7L)]
    [InlineData(null)]
    public void OtherDoctorsChild_SkipsTheVaccinePkApp(long? doctorId)
        => Assert.Equal(new long[] { 2, 3 }, PushService.ForChildDoctor(Phones(), doctorId).Select(t => t.Id));
}
