using AutoMapper;
using VaccineAPI.Controllers;
using VaccineAPI.ModelDTO;
using VaccineAPI.Models;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases;

// POST /api/doctor duplicate check. Sign-up no longer sends PhoneNo, so it must not be compared:
// a doctor with a blank PhoneNo used to block every new sign-up. The sign-in mobile is what must
// be unique among DOCTOR logins.
public class DoctorSignupDuplicateTests
{
    private static readonly IMapper Mapper = new MapperConfiguration(c => c.AddProfile<AutoMapperProfile>()).CreateMapper();

    private static DoctorDTO NewSignup(string mobile = "3001234567", string email = "new@example.com") => new DoctorDTO
    {
        DisplayName = "Ayesha Khan", Email = email, Password = "secret12",
        CountryCode = "92", MobileNumber = mobile, ShowMobile = false
    };

    private static void SeedDoctor(TestDb t, string mobile, string email, string phoneNo, string userType = "DOCTOR")
    {
        using var db = t.NewContext();
        var u = new User { MobileNumber = mobile, Password = "x", UserType = userType, CountryCode = "92" };
        db.Users.Add(u); db.SaveChanges();
        if (userType == "DOCTOR")
        {
            db.Doctors.Add(new Doctor { FirstName = "Old", DisplayName = "Old", Email = email, PhoneNo = phoneNo, UserId = u.Id });
            db.SaveChanges();
        }
    }

    [Fact]
    public void BlankPhoneNo_OnAnExistingDoctor_DoesNotBlockANewSignup()
    {
        using var t = new TestDb();
        SeedDoctor(t, "3009990001", "old@example.com", phoneNo: "");

        using (var db = t.NewContext())
        {
            var r = new DoctorController(db, Mapper, null!).Post(NewSignup());
            Assert.True(r.IsSuccess, r.Message);
        }
        using var chk = t.NewContext();
        Assert.Equal(2, chk.Doctors.Count());
        Assert.Single(chk.Users.Where(u => u.MobileNumber == "3001234567" && u.UserType == "DOCTOR"));
    }

    [Fact]
    public void MobileAlreadyADoctorLogin_IsRefused_EvenWithANewEmail()
    {
        using var t = new TestDb();
        SeedDoctor(t, "3001234567", "old@example.com", phoneNo: "");

        using (var db = t.NewContext())
        {
            var r = new DoctorController(db, Mapper, null!).Post(NewSignup(mobile: "03001234567"));
            Assert.False(r.IsSuccess);
            Assert.Equal("Phone number is already in use. Please try a different phone number.", r.Message);
        }
        using var chk = t.NewContext();
        Assert.Single(chk.Users.Where(u => u.MobileNumber == "3001234567" && u.UserType == "DOCTOR"));
    }

    [Fact]
    public void SameMobileAsAParent_DoesNotBlockADoctorSignup()
    {
        using var t = new TestDb();
        SeedDoctor(t, "3001234567", "", phoneNo: "", userType: "PARENT");

        using var db = t.NewContext();
        var r = new DoctorController(db, Mapper, null!).Post(NewSignup());
        Assert.True(r.IsSuccess, r.Message);
    }

    [Fact]
    public void EmailAlreadyUsed_IsRefused()
    {
        using var t = new TestDb();
        SeedDoctor(t, "3009990001", "new@example.com", phoneNo: "");

        using var db = t.NewContext();
        var r = new DoctorController(db, Mapper, null!).Post(NewSignup());
        Assert.False(r.IsSuccess);
        Assert.Equal("Email already exists. Please try another email.", r.Message);
    }

    [Fact]
    public void MobileAndEmailBothTaken_SaysBoth()
    {
        using var t = new TestDb();
        SeedDoctor(t, "3001234567", "new@example.com", phoneNo: "0421234567");

        using var db = t.NewContext();
        var r = new DoctorController(db, Mapper, null!).Post(NewSignup());
        Assert.False(r.IsSuccess);
        Assert.StartsWith("Both phone number and email are already in use.", r.Message);
    }

    // Owner's defaults, 2026-12-26. Reads every Allow* flag, so a new permission must start off too,
    // and the anonymous body must not be able to change any of them.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NewDoctor_StartsWithTheOwnersDefaultPermissions_WhateverTheBodySends(bool sent)
    {
        using var t = new TestDb();
        var dto = NewSignup();
        foreach (var p in typeof(DoctorDTO).GetProperties().Where(p => p.Name.StartsWith("Allow") && p.PropertyType == typeof(bool)))
            p.SetValue(dto, sent);

        using (var db = t.NewContext())
        {
            var r = new DoctorController(db, Mapper, null!).Post(dto);
            Assert.True(r.IsSuccess, r.Message);
        }
        using var chk = t.NewContext();
        var doctor = chk.Doctors.Single();
        var on = typeof(Doctor).GetProperties()
            .Where(p => p.Name.StartsWith("Allow") && p.PropertyType == typeof(bool) && (bool)p.GetValue(doctor)!)
            .Select(p => p.Name).OrderBy(n => n);
        Assert.Equal(new[] { "AllowChart", "AllowClinicBooking", "AllowColdChain", "AllowFollowUp", "AllowInvoice" }, on);
    }
}
