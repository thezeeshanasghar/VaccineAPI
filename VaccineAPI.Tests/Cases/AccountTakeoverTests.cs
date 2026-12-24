using Microsoft.Extensions.Configuration;
using VaccineAPI.Controllers;
using VaccineAPI.ModelDTO;
using VaccineAPI.Models;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases;

// Two public routes could hand a parent's password to a stranger. Only the refusing paths are run
// here: the success path of user/verify sends a real email.
public class AccountTakeoverTests
{
    static readonly DateTime Dob = new DateTime(2025, 3, 14);

    static (TestDb db, long clinic, int agent) World(string childEmail)
    {
        var t = new TestDb();
        using var db = t.NewContext();
        var du = new User { MobileNumber = "3001110001", Password = "x", UserType = "DOCTOR", CountryCode = "92" };
        var pu = new User { MobileNumber = "3337770199", Password = "secret-1", UserType = "PARENT", CountryCode = "92" };
        db.Users.AddRange(du, pu); db.SaveChanges();
        var doctor = new Doctor { FirstName = "A", UserId = du.Id };
        db.Doctors.Add(doctor); db.SaveChanges();
        var clinic = new Clinic { Name = "A-Gulberg", DoctorId = doctor.Id };
        db.Clinics.Add(clinic); db.SaveChanges();
        var agent = new Agent { Name = "Ali", PhoneNumber = "03001234567", Password = "x", AgentCode = "A-1", ClinicId = clinic.Id, CanRegisterTravel = true };
        db.Agents.Add(agent); db.SaveChanges();
        db.Childs.Add(new Child { Name = "Hassan", FatherName = "Raza", DOB = Dob, Email = childEmail, ClinicId = clinic.Id, UserId = pu.Id });
        db.SaveChanges();
        return (t, clinic.Id, agent.Id);
    }

    [Fact]
    public void Recovery_WithNoEmailOnFile_RefusesAndDoesNotSaveTheCallersEmail()
    {
        var (t, _, _) = World("");
        using (t)
        {
            using (var db = t.NewContext())
            {
                var r = new UserController(db, null!, new ConfigurationBuilder().Build())
                    .VerifyChild(new ChildDTO { Name = "Hassan", FatherName = "Raza", DOB = Dob, Email = "stranger@example.com" }).Value!;
                Assert.False(r.IsSuccess);
                Assert.Equal("We could not send your password. Please contact your clinic.", r.Message);
            }
            using var check = t.NewContext();
            Assert.Equal("", check.Childs.Single().Email);
        }
    }

    // Owner 2026-12-24: recovery also needs the sign-in mobile number and the email on file.
    // Every case below has an email on file, so only the new checks can refuse it.
    [Theory]
    [InlineData("", "parent@example.com")]                  // old apps send no mobile number
    [InlineData("3337770100", "parent@example.com")]        // wrong mobile number
    [InlineData("3337770199", "")]                          // no email typed
    [InlineData("3337770199", "stranger@example.com")]      // email not the one on file
    public void Recovery_NeedsTheSignInMobileAndTheEmailOnFile(string mobile, string email)
    {
        var (t, _, _) = World("parent@example.com");
        using (t)
        {
            using var db = t.NewContext();
            var r = new UserController(db, null!, new ConfigurationBuilder().Build())
                .VerifyChild(new ChildDTO { Name = "Hassan", FatherName = "Raza", DOB = Dob, CountryCode = "92", MobileNumber = mobile, Email = email }).Value!;
            Assert.False(r.IsSuccess);
            Assert.Equal("We could not send your password. Please contact your clinic.", r.Message);
        }
    }

    // Matching details get past the record check: the next step is the email send, which has no
    // sender in tests, so it answers with the send-failure message instead of the no-match one.
    [Theory]
    [InlineData("92", "3337770199", "parent@example.com")]
    [InlineData("+92", "0333-7770199", " Parent@Example.com ")] // leading 0, dashes, case and spaces
    [InlineData("", "03337770199", "parent@example.com")]        // country code defaults to 92
    public void Recovery_WithTheRightMobileAndEmail_PassesTheRecordCheck(string cc, string mobile, string email)
    {
        var (t, _, _) = World("parent@example.com");
        using (t)
        {
            using var db = t.NewContext();
            var r = new UserController(db, null!, new ConfigurationBuilder().Build())
                .VerifyChild(new ChildDTO { Name = "Hassan", FatherName = "Raza", DOB = Dob, CountryCode = cc, MobileNumber = mobile, Email = email }).Value!;
            Assert.NotEqual("We could not send your password. Please contact your clinic.", r.Message);
        }
    }

    [Fact]
    public void AgentRegister_ForANumberThatHasAnAccount_RefusesAndReturnsNothing()
    {
        var (t, clinic, agent) = World("parent@example.com");
        using (t)
        {
            using (var db = t.NewContext())
            {
                var r = new ChildController(db, null!, null!, new ConfigurationBuilder().Build()).PostAgentChild(new ChildDTO
                {
                    AgentId = agent, ClinicId = clinic, Type = "travel", Name = "Stranger Kid", FatherName = "Stranger",
                    DOB = Dob, CountryCode = "92", MobileNumber = "3337770199", Email = "stranger@example.com"
                });
                Assert.False(r.IsSuccess);
                Assert.Null(r.ResponseData);
            }
            using var check = t.NewContext();
            Assert.Single(check.Childs);
        }
    }
}
