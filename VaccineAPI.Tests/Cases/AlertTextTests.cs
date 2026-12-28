using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using VaccineAPI.Controllers;
using VaccineAPI.Models;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases;

// ALERT_APP_LINK_SPEC.md v2: reminder that leads with the Vaccine.pk app. The text holds a password and a
// sign-in link, so callers with no token are refused even while the API is in Log mode.
public class AlertTextTests
{
    static readonly DateTime Today = new DateTime(2027, 2, 1);
    static readonly User Parent = new User { MobileNumber = "3005550123", CountryCode = "92", Password = "4821" };
    const string Url = "https://client.vaccinationcentre.com/child/vaccine/7?t=abc";

    [Fact]
    public void OneDose_IsAndWas()
    {
        Assert.Equal("Ali Raza's Influenza vaccine is due on 14 Feb 2027.",
            AlertText.VaccineLine("Ali Raza", new[] { "Influenza " }, new DateTime(2027, 2, 14), Today));
        Assert.Equal("Ali Raza's Influenza vaccine was due on 14 Jan 2027.",
            AlertText.VaccineLine("Ali Raza", new[] { "Influenza" }, new DateTime(2027, 1, 14), Today));
    }

    [Fact]
    public void SeveralDoses_AreListed() =>
        Assert.Equal("Ali Raza's vaccines are due on 14 Feb 2027: Influenza, Typhoid.",
            AlertText.VaccineLine("Ali Raza", new[] { "Influenza", "Typhoid" }, new DateTime(2027, 2, 14), Today));

    [Fact]
    public void WithoutApp_IsExactlyTheApprovedText()
    {
        var expected = string.Join("\n",
            "Assalam o Alaikum, *Ali Raza's Influenza vaccine is due on 14 Feb 2027.*", "",
            "📱 *Book it in the free Vaccine.pk app:*",
            "https://play.google.com/store/apps/details?id=vaccine.pk.app&referrer=utm_source%3Dalert", "",
            "In the app you can:", "✅ Book a visit", "✅ See all your children's vaccines", "✅ Get a reminder before the next one", "",
            "*Already installed, or on iPhone?* Open Ali Raza's record, no password needed (works for 7 days):", Url, "",
            "Sign-in ID: 3005550123", "Password: 4821", "", "Vaccine.pk");
        Assert.Equal(expected, AlertText.WhatsApp("Ali Raza's Influenza vaccine is due on 14 Feb 2027.", false, "Ali Raza", Url, Parent, false));
    }

    [Fact]
    public void WithApp_IsShort_AndHasNoDownloadOrPassword()
    {
        var expected = string.Join("\n",
            "Assalam o Alaikum, *Ali Raza's Influenza vaccine is due on 14 Feb 2027.*", "",
            "📱 *Open it in your Vaccine.pk app and book a visit:*", Url, "", "Vaccine.pk");
        Assert.Equal(expected, AlertText.WhatsApp("Ali Raza's Influenza vaccine is due on 14 Feb 2027.", false, "Ali Raza", Url, Parent, true));
        Assert.DoesNotContain("4821", AlertText.Sms("x", Url, Parent, true));
    }

    [Fact]
    public void ForeignNumber_NamesTheCountryCode()
    {
        var uk = new User { MobileNumber = "7700900123", CountryCode = "+44", Password = "1" };
        Assert.Contains("ID: 7700900123\nCountry code: +44\nPassword: 1", AlertText.Sms("x", Url, uk, false));
        Assert.DoesNotContain("Country code", AlertText.Sms("x", Url, Parent, false));
    }

    sealed class World : IDisposable
    {
        public readonly TestDb Db = new TestDb();
        public long ChildId, FollowUpId, ParentId, PaId;
        public World(long doctorId = 1)
        {
            using var db = Db.NewContext();
            var du = new User { MobileNumber = "3001110001", Password = "x", UserType = "DOCTOR", CountryCode = "92" };
            var pu = new User { MobileNumber = "3005550123", Password = "4821", UserType = "PARENT", CountryCode = "92" };
            var pa = new User { MobileNumber = "3001110003", Password = "x", UserType = "PA", CountryCode = "92" };
            db.Users.AddRange(du, pu, pa); db.SaveChanges();
            db.Doctors.Add(new Doctor { Id = doctorId, FirstName = "A", UserId = du.Id }); db.SaveChanges();
            var clinic = new Clinic { Name = "Gulberg", DoctorId = doctorId };
            var other = new Clinic { Name = "DHA", DoctorId = doctorId };
            db.Clinics.AddRange(clinic, other); db.SaveChanges();
            var child = new Child { Name = "Ali Raza", DOB = new DateTime(2024, 3, 12), ClinicId = clinic.Id, UserId = pu.Id };
            db.Childs.Add(child); db.SaveChanges();
            var v = new Vaccine { Name = "Influenza" }; db.Vaccines.Add(v); db.SaveChanges();
            var d = new Dose { Name = "Influenza", VaccineId = v.Id }; db.Doses.Add(d); db.SaveChanges();
            db.Schedules.Add(new Schedule { ChildId = child.Id, DoseId = d.Id, Date = new DateTime(2099, 2, 14) });
            var f = new FollowUp { ChildId = child.Id, DoctorId = doctorId, Disease = "Growth", CurrentVisitDate = new DateTime(2026, 1, 1), NextVisitDate = new DateTime(2099, 2, 14) };
            db.FollowUps.Add(f); db.SaveChanges();
            ChildId = child.Id; ParentId = pu.Id; FollowUpId = f.Id;
        }
        public void Dispose() => Db.Dispose();
    }

    static Response<AlertTextDTO> Call(World w, AuthIdentity? id, bool followUp = false)
    {
        var saved = AuthContext.Accessor;
        var http = new DefaultHttpContext();
        if (id != null) http.Items["auth.identity"] = id;
        AuthContext.Accessor = new HttpContextAccessor { HttpContext = http };
        try
        {
            using var db = w.Db.NewContext();
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["LinkLogin:Secret"] = "test-secret-test-secret-test-secret-1234" }).Build();
            var c = new AlertTextController(db, cfg);
            return followUp ? c.FollowUp(w.FollowUpId) : c.Vaccine(w.ChildId, new DateTime(2099, 2, 14));
        }
        finally { AuthContext.Accessor = saved; }
    }

    static AuthIdentity Doc(long doctorId) => new AuthIdentity { UserId = 1, Role = "DOCTOR", DoctorId = doctorId };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoToken_IsRefused_InLogMode(bool followUp)
    {
        using var w = new World();
        var r = Call(w, null, followUp);
        Assert.False(r.IsSuccess);
        Assert.Null(r.ResponseData);
    }

    [Fact]
    public void ParentAgentOtherDoctorAndUnassignedPa_AreRefused()
    {
        using var w = new World();
        Assert.False(Call(w, new AuthIdentity { UserId = w.ParentId, Role = "PARENT" }).IsSuccess);
        Assert.False(Call(w, new AuthIdentity { UserId = 1, Role = "AGENT" }).IsSuccess);
        Assert.False(Call(w, Doc(2)).IsSuccess);
        Assert.False(Call(w, new AuthIdentity { UserId = 3, Role = "PA", DoctorId = 1, PaId = 99 }).IsSuccess);
    }

    [Fact]
    public void OtherDoctorsPatients_KeepTheirOldText()
    {
        using var w = new World(doctorId: 5);
        Assert.False(Call(w, Doc(5)).IsSuccess);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Doctor1_GetsTheText_WithAWorkingSignInLink(bool followUp)
    {
        using var w = new World();
        var r = Call(w, Doc(1), followUp);
        Assert.True(r.IsSuccess, r.Message);
        Assert.False(r.ResponseData!.HasApp);
        Assert.Contains("free Vaccine.pk app", r.ResponseData.WhatsApp);
        Assert.Contains(followUp ? "follow-up visit is on 14 Feb 2099" : "Influenza vaccine is due on 14 Feb 2099", r.ResponseData.WhatsApp);
        var token = Uri.UnescapeDataString(r.ResponseData.WhatsApp.Split("?t=")[1].Split('\n')[0]);
        Assert.True(LinkLoginToken.Validate(token, "test-secret-test-secret-test-secret-1234", out var uid, out var cid));
        Assert.Equal((w.ParentId, w.ChildId), (uid, cid));
    }

    [Theory]
    [InlineData("parent-vpk", true)]
    [InlineData("parent-vc", false)]
    public void HasApp_OnlyForTheVaccinePkApp(string flavor, bool expected)
    {
        using var w = new World();
        using (var db = w.Db.NewContext())
        {
            db.DeviceTokens.Add(new DeviceToken { RecipientType = "PARENT", RecipientId = w.ParentId, Token = "t", AppFlavor = flavor });
            db.SaveChanges();
        }
        var r = Call(w, Doc(1));
        Assert.Equal(expected, r.ResponseData!.HasApp);
        Assert.Equal(!expected, r.ResponseData.WhatsApp.Contains("play.google.com"));
    }
}
