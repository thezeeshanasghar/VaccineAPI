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
