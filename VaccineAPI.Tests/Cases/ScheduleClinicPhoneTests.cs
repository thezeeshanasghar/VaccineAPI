using AutoMapper;
using Microsoft.Extensions.Configuration;
using VaccineAPI.Controllers;
using VaccineAPI.Models;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases;

// The parent app builds its "WhatsApp the clinic" link from this field; the Clinic object itself is
// not mapped onto a child.
public class ScheduleClinicPhoneTests
{
    [Theory]
    [InlineData(1, "03001234567")]   // Doctor 1
    [InlineData(2, null)]            // any other doctor: no contact button
    public async Task ChildSchedule_CarriesTheClinicPhoneForDoctor1Only(long doctorId, string? expected)
    {
        using var t = new TestDb();
        long childId;
        using (var db = t.NewContext())
        {
            var du = new User { MobileNumber = "3001110001", Password = "x", UserType = "DOCTOR", CountryCode = "92" };
            var pu = new User { MobileNumber = "3337770199", Password = "x", UserType = "PARENT", CountryCode = "92" };
            db.Users.AddRange(du, pu); db.SaveChanges();
            var doctor = new Doctor { Id = doctorId, FirstName = "A", UserId = du.Id };
            db.Doctors.Add(doctor); db.SaveChanges();
            var clinic = new Clinic { Name = "A-Gulberg", DoctorId = doctor.Id, PhoneNumber = "03001234567" };
            db.Clinics.Add(clinic); db.SaveChanges();
            var child = new Child { Name = "Hassan", DOB = new DateTime(2025, 3, 14), ClinicId = clinic.Id, UserId = pu.Id };
            db.Childs.Add(child); db.SaveChanges();
            var vaccine = new Vaccine { Name = "BCG" };
            db.Vaccines.Add(vaccine); db.SaveChanges();
            var dose = new Dose { Name = "BCG", VaccineId = vaccine.Id };
            db.Doses.Add(dose); db.SaveChanges();
            db.Schedules.Add(new Schedule { ChildId = child.Id, DoseId = dose.Id, Date = new DateTime(2025, 3, 15) });
            db.SaveChanges();
            childId = child.Id;
        }

        var mapper = new MapperConfiguration(c => c.AddProfile<AutoMapperProfile>()).CreateMapper();
        using var read = t.NewContext();
        var r = await new ChildController(read, mapper, null!, new ConfigurationBuilder().Build()).GetChildSchedule((int)childId);

        Assert.True(r.IsSuccess, r.Message);
        Assert.Equal(expected, Assert.Single(r.ResponseData!).Child.ClinicPhone);
    }
}
