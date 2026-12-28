using System.Net;
using System.Net.Sockets;
using System.Text;
using AutoMapper;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using VaccineAPI.Controllers;
using VaccineAPI.ModelDTO;
using VaccineAPI.Models;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases;

// SEND_APP_LOGIN_SPEC.md. The routes return a password and a sign-in link, so callers with no token are
// refused even while the API is in Log mode.
public class AppLoginTests
{
    static readonly User Parent = new User { MobileNumber = "3005550123", CountryCode = "92", Password = "4821" };
    const string Url = "https://client.vaccinationcentre.com/child/vaccine/7?t=abc";

    [Fact]
    public void Doctor1_IsExactlyTheApprovedText() => Assert.Equal(string.Join("\n",
            "Assalam o Alaikum, here is Ali Raza's vaccination record.", "",
            "1. On Android, first get the Vaccine.pk app:",
            "https://play.google.com/store/apps/details?id=vaccine.pk.app&referrer=utm_source%3Dapplogin", "",
            "2. Then tap here to open the record, no password needed:", Url, "",
            "On iPhone, just tap link 2.", "",
            "Link 2 works for 7 days. After that, sign in to the app, or on iPhone at client.vaccinationcentre.com:",
            "ID: 3005550123", "Password: 4821", "",
            "This login shows every child registered with us on this number. Please do not forward this message.", "",
            "Clinic: 042 5550100"),
        AppLoginText.WhatsApp("ALI RAZA", Url, Parent, true, "042 5550100"));

    [Fact]
    public void OtherDoctor_HasNoAppLine_NoVaccinePk_AndNoEmptyClinicLine() => Assert.Equal(string.Join("\n",
            "Assalam o Alaikum, here is Ali Raza's vaccination record.", "",
            "Tap here to open it, no password needed:", Url, "",
            "This link works for 7 days. After that, sign in at client.vaccinationcentre.com:",
            "ID: 3005550123", "Password: 4821", "",
            "This login shows every child registered on this number. Please do not forward this message."),
        AppLoginText.WhatsApp("ali raza ", Url, Parent, false, " "));

    [Fact]
    public void ForeignNumber_NamesTheCountryCode() => Assert.Contains("ID: 7700900123\nCountry code: +44\nPassword: 1",
        AppLoginText.WhatsApp("A", Url, new User { MobileNumber = "7700900123", CountryCode = "44", Password = "1" }, true, null));

    sealed class World : IDisposable
    {
        public readonly TestDb Db = new TestDb();
        public long ChildId, ParentId, PaId, ClinicId;
        public World(long doctorId = 1, string email = "parent@example.com", bool paMaySend = true, bool paInClinic = true)
        {
            using var db = Db.NewContext();
            var du = new User { MobileNumber = "3001110001", Password = "x", UserType = "DOCTOR", CountryCode = "92" };
            var pu = new User { MobileNumber = "3005550123", Password = "<4821>", UserType = "PARENT", CountryCode = "92" };
            var au = new User { MobileNumber = "3001110003", Password = "x", UserType = "PA", CountryCode = "92" };
            db.Users.AddRange(du, pu, au); db.SaveChanges();
            db.Doctors.Add(new Doctor { Id = doctorId, FirstName = "A", UserId = du.Id }); db.SaveChanges();
            var clinic = new Clinic { Name = "Gulberg", DoctorId = doctorId, PhoneNumber = "042 5550100" };
            var other = new Clinic { Name = "DHA", DoctorId = doctorId };
            db.Clinics.AddRange(clinic, other);
            var pa = new PersonalAssistant { Name = "Pa", UserId = au.Id, DoctorId = doctorId };
            db.PersonalAssistant.Add(pa); db.SaveChanges();
            db.PaAccess.Add(new PaAccess { PersonalAssistantId = pa.Id, ClinicId = paInClinic ? clinic.Id : other.Id });
            db.PaPermissions.Add(new PaPermission { PaId = pa.Id, SendSmsPatient = paMaySend });
            var child = new Child { Name = "ALI RAZA", DOB = new DateTime(2024, 3, 12), Email = email, ClinicId = clinic.Id, UserId = pu.Id };
            db.Childs.Add(child); db.SaveChanges();
            (ChildId, ParentId, PaId, ClinicId) = (child.Id, pu.Id, pa.Id, clinic.Id);
        }
        public void Dispose() => Db.Dispose();
    }

    static readonly IConfiguration Cfg = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["LinkLogin:Secret"] = "test-secret-test-secret-test-secret-1234" }).Build();

    static T As<T>(World w, AuthIdentity? id, Func<Context, T> run)
    {
        var saved = AuthContext.Accessor;
        var http = new DefaultHttpContext();
        if (id != null) http.Items["auth.identity"] = id;
        AuthContext.Accessor = new HttpContextAccessor { HttpContext = http };
        try { using var db = w.Db.NewContext(); return run(db); }
        finally { AuthContext.Accessor = saved; }
    }

    static Response<AppLoginDTO> Get(World w, AuthIdentity? id) => As(w, id, db => new AppLoginController(db, Cfg).Get(w.ChildId));
    static Response<DateTime?> Wa(World w, AuthIdentity? id) => As(w, id, db => new AppLoginController(db, Cfg).WhatsAppOpened(w.ChildId));
    static Response<DateTime?> Mail(World w, AuthIdentity? id) => As(w, id, db => new AppLoginController(db, Cfg).SendEmail(w.ChildId));

    static AuthIdentity Doc(long doctorId = 1) => new AuthIdentity { UserId = 1, Role = "DOCTOR", DoctorId = doctorId };
    static AuthIdentity Pa(World w) => new AuthIdentity { UserId = 3, Role = "PA", DoctorId = 1, PaId = w.PaId };

    static void AllRefused(World w, AuthIdentity? id)
    {
        var g = Get(w, id);
        Assert.False(g.IsSuccess);
        Assert.Null(g.ResponseData);
        Assert.False(Wa(w, id).IsSuccess);
        Assert.False(Mail(w, id).IsSuccess);
        using var db = w.Db.NewContext();
        Assert.Empty(db.AppLoginSent);
    }

    [Fact]
    public void NoToken_Parent_Agent_AndOtherDoctor_AreRefusedOnEveryRoute()
    {
        using var w = new World();
        AllRefused(w, null);
        AllRefused(w, new AuthIdentity { UserId = w.ParentId, Role = "PARENT" });
        AllRefused(w, new AuthIdentity { UserId = 1, Role = "AGENT", DoctorId = 1 });
        AllRefused(w, Doc(2));
    }

    [Fact]
    public void Pa_NeedsThePermission_AndTheClinic()
    {
        using (var w = new World(paMaySend: false)) AllRefused(w, Pa(w));
        using (var w = new World(paInClinic: false)) AllRefused(w, Pa(w));
        using (var w = new World()) Assert.True(Get(w, Pa(w)).IsSuccess);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(5, false)]
    public void Text_HasAWorkingSignInLink_AndTheAppOnlyForDoctor1(long doctorId, bool hasApp)
    {
        using var w = new World(doctorId);
        var r = Get(w, Doc(doctorId));
        Assert.True(r.IsSuccess, r.Message);
        Assert.Equal(("92", "3005550123", "parent@example.com"), (r.ResponseData!.CountryCode, r.ResponseData.MobileNumber, r.ResponseData.Email));
        Assert.Equal(hasApp, r.ResponseData.WhatsApp.Contains("Vaccine.pk"));
        var token = Uri.UnescapeDataString(r.ResponseData.WhatsApp.Split("?t=")[1].Split('\n')[0]);
        Assert.True(LinkLoginToken.Validate(token, "test-secret-test-secret-test-secret-1234", out var uid, out var cid));
        Assert.Equal((w.ParentId, w.ChildId), (uid, cid));
        Assert.Null(r.ResponseData.WhatsAppOpenedAt);
        Assert.Equal("Ali Raza", r.ResponseData.Name);
    }

    [Fact]
    public void WhatsAppOpened_IsStamped_AndEmailIsNot()
    {
        using var w = new World();
        Assert.True(Wa(w, Doc()).IsSuccess);
        var r = Get(w, Doc()).ResponseData!;
        Assert.NotNull(r.WhatsAppOpenedAt);
        Assert.Null(r.EmailSentAt);
    }

    // The API may go live before the owner has run add_app_login_sent.sql.
    [Fact]
    public void MissingTable_StillGivesTheText()
    {
        using var w = new World();
        using (var db = w.Db.NewContext()) db.Database.ExecuteSqlRaw("DROP TABLE apploginsent");
        var r = Get(w, Doc());
        Assert.True(r.IsSuccess, r.Message);
        Assert.Contains("ID: 3005550123", r.ResponseData!.WhatsApp);
        Assert.True(Wa(w, Doc()).IsSuccess);
    }

    [Fact]
    public void Email_NoAddressOrFailedSend_LeavesNoStamp()
    {
        using (var w = new World(email: ""))
            Assert.Equal("No email saved for this patient.", Mail(w, Doc()).Message);
        using (var w = new World())
        {
            Assert.False(Mail(w, Doc()).IsSuccess);     // no sender configured
            Assert.Null(Get(w, Doc()).ResponseData!.EmailSentAt);
        }
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(5, false)]
    public void Email_IsSentOnce_ThenRefusedForAMinute(long doctorId, bool hasApp)
    {
        using var w = new World(doctorId);
        using var smtp = new Smtp();
        using (var db = w.Db.NewContext())
        {
            db.AppEmailSettings.Add(new AppEmailSetting { Host = "127.0.0.1", Port = smtp.Port, FromEmail = "clinic@example.com", FromName = "Clinic" });
            db.SaveChanges();
        }
        var first = Mail(w, Doc(doctorId));
        Assert.True(first.IsSuccess, first.Message);
        Assert.NotNull(Get(w, Doc(doctorId)).ResponseData!.EmailSentAt);
        Assert.Equal("This email was sent less than a minute ago.", Mail(w, Doc(doctorId)).Message);

        var mail = smtp.Text();
        Assert.Contains("RCPT TO:<parent@example.com>", mail);
        var body = smtp.Body();
        Assert.Equal(hasApp, body.Contains("Get the Vaccine.pk app"));
        Assert.Equal(hasApp, body.Contains("Vaccine.pk"));
        Assert.Contains("Open the record", body);
        Assert.Contains("&lt;4821&gt;", body);          // values are HTML-encoded
        Assert.DoesNotContain("<4821>", body);
        Assert.Contains("Clinic: 042 5550100", body);
    }

    static ChildDTO NewTravelChild(World w, long? agent = null) => new ChildDTO
    {
        AgentId = agent, ClinicId = w.ClinicId, Type = "travel", Name = "sara khan", FatherName = "khan", Gender = "Girl",
        DOB = new DateTime(2024, 3, 12), CountryCode = "92", MobileNumber = "3337770123", Password = "1234", Email = ""
    };

    static IMapper Mapper() => new MapperConfiguration(c => c.AddProfile<AutoMapperProfile>()).CreateMapper();

    [Fact]
    public void Registration_ReturnsTheRecordLink_ToStaffOnly()
    {
        using var w = new World();
        var r = As(w, Doc(), db => new ChildController(db, Mapper(), null!, Cfg).Post(NewTravelChild(w)));
        Assert.True(r.IsSuccess, r.Message);
        Assert.StartsWith("https://client.vaccinationcentre.com/child/vaccine/" + r.ResponseData!.Id + "?t=", r.ResponseData.RecordUrl);

        using var w2 = new World();
        var none = NewTravelChild(w2);
        none.RecordUrl = "https://evil.example";
        Assert.Null(As(w2, null, db => new ChildController(db, Mapper(), null!, Cfg).Post(none)).ResponseData!.RecordUrl);
    }

    [Fact]
    public void AgentRegistration_NeverReturnsTheRecordLink()
    {
        using var w = new World();
        long agent;
        using (var db = w.Db.NewContext())
        {
            var a = new Agent { Name = "Ag", CanRegisterTravel = true };
            db.Agents.Add(a); db.SaveChanges(); agent = a.Id;
        }
        // Even if the caller holds a staff token, this route must not hand the link out.
        var r = As(w, Doc(), db => new ChildController(db, Mapper(), null!, Cfg).PostAgentChild(NewTravelChild(w, agent)));
        Assert.True(r.IsSuccess, r.Message);
        Assert.Null(r.ResponseData!.RecordUrl);
    }

    // Accepts one mail and keeps the conversation.
    sealed class Smtp : IDisposable
    {
        readonly TcpListener _l = new TcpListener(IPAddress.Loopback, 0);
        readonly StringBuilder _text = new StringBuilder();
        readonly Task _run;
        public int Port { get; }
        public Smtp()
        {
            _l.Start();
            Port = ((IPEndPoint)_l.LocalEndpoint).Port;
            _run = Task.Run(() =>
            {
                using var c = _l.AcceptTcpClient();
                using var s = new StreamReader(c.GetStream(), Encoding.ASCII);
                using var o = new StreamWriter(c.GetStream(), Encoding.ASCII) { AutoFlush = true, NewLine = "\r\n" };
                o.WriteLine("220 test");
                bool data = false;
                string? line;
                while ((line = s.ReadLine()) != null)
                {
                    _text.Append(line).Append('\n');
                    if (data) { if (line == ".") { data = false; o.WriteLine("250 ok"); } continue; }
                    if (line == "DATA") { data = true; o.WriteLine("354 go"); }
                    else if (line == "QUIT") { o.WriteLine("221 bye"); return; }
                    else o.WriteLine("250 ok");
                }
            });
        }
        public string Text() { _run.Wait(5000); return _text.ToString(); }
        public string Body()
        {
            var raw = Text();
            var part = raw.Substring(raw.IndexOf("\n\n", raw.IndexOf("DATA\n")) + 2).Split("\n.\n")[0];
            if (raw.Contains("base64")) return Encoding.UTF8.GetString(Convert.FromBase64String(part.Replace("\n", "")));
            part = part.Replace("=\n", "").Replace("\n..", "\n.");
            return System.Text.RegularExpressions.Regex.Replace(part, "=([0-9A-F]{2})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
        }
        public void Dispose() => _l.Stop();
    }
}
