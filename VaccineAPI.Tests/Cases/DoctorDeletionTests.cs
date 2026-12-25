using System.Reflection;
using AutoMapper;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using VaccineAPI.Controllers;
using VaccineAPI.ModelDTO;
using VaccineAPI.Models;
using VaccineAPI.Services;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases;

// Spec: DOCTOR_SIGNUP_DELETE_SPEC.md
public class DoctorDeletionTests
{
    private static readonly IMapper Mapper = new MapperConfiguration(c => c.AddProfile<AutoMapperProfile>()).CreateMapper();

    private static (long doctorId, string mobile) Seed(TestDb t, string mobile)
    {
        using var db = t.NewContext();
        User U(string m, string type) { var u = new User { MobileNumber = m, Password = "secret-pass", UserType = type, CountryCode = "92" }; db.Users.Add(u); db.SaveChanges(); return u; }
        if (!db.Doctors.Any()) { db.Doctors.Add(new Doctor { FirstName = "Owner", DisplayName = "Owner", UserId = U("3000000001", "DOCTOR").Id }); db.SaveChanges(); }
        var d = new Doctor { FirstName = "Ayesha", DisplayName = "Dr Ayesha", Email = "a@example.com", PMDC = "123", PhoneNo = mobile, SmtpPassword = "smtp", ValidUpto = DateTime.UtcNow.AddDays(9), UserId = U(mobile, "DOCTOR").Id };
        db.Doctors.Add(d); db.SaveChanges();
        db.Clinics.Add(new Clinic { Name = "Own number", PhoneNumber = "0" + mobile, DoctorId = d.Id, IsOnline = true });
        var c = new Clinic { Name = "Landline", PhoneNumber = "0511234567", DoctorId = d.Id };
        db.Clinics.Add(c); db.SaveChanges();
        db.Childs.Add(new Child { Name = "Kid", ClinicId = c.Id, UserId = U("3110000000", "PARENT").Id });
        db.PersonalAssistant.Add(new PersonalAssistant { Name = "PA", DoctorId = d.Id, UserId = U("3120000000", "PA").Id, IsActive = true, IsVerified = true });
        db.DeviceTokens.Add(new DeviceToken { RecipientType = "DOCTOR", RecipientId = d.Id, Token = "x" });
        db.SaveChanges();
        return (d.Id, mobile);
    }

    private static DoctorDeletionController.Credentials Cred(string mobile, string pw = "secret-pass") =>
        new() { CountryCode = "92", MobileNumber = "0" + mobile, Password = pw };

    [Fact]
    public void Request_Twice_KeepsOne_AndCancelClosesIt()
    {
        using var t = new TestDb(); var (id, m) = Seed(t, "3331110001");
        using var db = t.NewContext(); var c = new DoctorDeletionController(db);
        Assert.False(c.Ask(Cred(m, "wrong")).IsSuccess);
        var a = c.Ask(Cred(m)); var b = c.Ask(Cred(m));
        Assert.True(a.IsSuccess); Assert.Equal(a.ResponseData!.DueAt, b.ResponseData!.DueAt);
        Assert.Single(db.DoctorDeletionRequests);
        Assert.True(c.Cancel(Cred(m)).IsSuccess);
        Assert.Equal(DoctorDeletionRequest.Cancelled, db.DoctorDeletionRequests.Single().Status);
        Assert.False(c.Approve(db.DoctorDeletionRequests.Single().Id, new() { MobileNumber = m }).IsSuccess);
        Assert.Equal("Dr Ayesha", db.Doctors.Single(d => d.Id == id).DisplayName);
    }

    [Fact]
    public void OwnerDoctor_CannotBeDeleted()
    {
        using var t = new TestDb(); Seed(t, "3331110002");
        using var db = t.NewContext();
        Assert.False(new DoctorDeletionController(db).Ask(Cred("3000000001")).IsSuccess);
        Assert.Empty(db.DoctorDeletionRequests);
    }

    [Fact]
    public void Approve_ErasesTheDoctor_KeepsPatients_AndFreesTheNumber()
    {
        using var t = new TestDb(); var (id, m) = Seed(t, "3331110003");
        using (var db = t.NewContext())
        {
            var c = new DoctorDeletionController(db); c.Ask(Cred(m));
            var row = Assert.Single(c.List().ResponseData!);
            Assert.Equal((2, 1, 1), (row.Clinics, row.Patients, row.Assistants));
            Assert.False(c.Approve(row.Id, new() { MobileNumber = "3009999999" }).IsSuccess);
            Assert.True(c.Approve(row.Id, new() { MobileNumber = "0" + m }).IsSuccess);
            Assert.False(c.Approve(row.Id, new() { MobileNumber = "0" + m }).IsSuccess);
        }
        using var chk = t.NewContext();
        var d = chk.Doctors.Single(x => x.Id == id); var u = chk.Users.Single(x => x.Id == d.UserId);
        Assert.Equal(DoctorEraser.ErasedName, d.DisplayName);
        Assert.Equal("", d.Email + d.PMDC + d.PhoneNo + d.SmtpPassword); Assert.Null(d.ValidUpto);
        Assert.Equal("deleted-" + id, u.MobileNumber); Assert.NotEqual("secret-pass", u.Password);
        Assert.Single(chk.Childs); Assert.Equal(2, chk.Clinics.Count(x => x.DoctorId == id));
        Assert.Equal("", chk.Clinics.Single(x => x.Name == "Own number").PhoneNumber);
        Assert.Equal("0511234567", chk.Clinics.Single(x => x.Name == "Landline").PhoneNumber);
        Assert.False(chk.PersonalAssistant.Single().IsActive); Assert.Empty(chk.DeviceTokens);
        Assert.Equal("Owner", chk.Doctors.Single(x => x.FirstName == "Owner").DisplayName);
        var again = new DoctorController(chk, Mapper, null!).Post(new DoctorDTO { DisplayName = "Dr. Ayesha", Email = "a@example.com", Password = "new-secret", CountryCode = "92", MobileNumber = m });
        Assert.True(again.IsSuccess, again.Message); Assert.Equal("", again.ResponseData!.Password);
    }

    [Theory]
    [InlineData(null, 401)] [InlineData("DOCTOR", 403)] [InlineData("SUPERADMIN", 0)]
    public void AdminOnly_BlocksEvenWithNoToken(string? role, int expected)
    {
        var saved = AuthContext.Accessor; var http = new DefaultHttpContext();
        if (role != null) http.Items["auth.identity"] = new AuthIdentity { UserId = 1, Role = role };
        AuthContext.Accessor = new HttpContextAccessor { HttpContext = http };
        try
        {
            var ctx = new ActionExecutingContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), new List<IFilterMetadata>(), new Dictionary<string, object?>(), new object());
            new AdminOnlyAttribute().OnActionExecuting(ctx);
            Assert.Equal(expected, (ctx.Result as JsonResult)?.StatusCode ?? 0);
        }
        finally { AuthContext.Accessor = saved; }
    }

    [Theory]
    [InlineData(typeof(DoctorController), "GetDoc")] [InlineData(typeof(DoctorController), "Delete")]
    [InlineData(typeof(DoctorController), "UpdatePermissions")] [InlineData(typeof(DoctorController), "ChangeValidity")]
    [InlineData(typeof(DoctorDeletionController), "List")] [InlineData(typeof(DoctorDeletionController), "Approve")]
    public void AdminActions_CarryAdminOnly(Type c, string method) =>
        Assert.NotNull(c.GetMethod(method)!.GetCustomAttribute<AdminOnlyAttribute>());

    [Fact]
    public void AllDoc_CarriesNoPasswords_AndSignupIgnoresAUserInTheBody()
    {
        Assert.False(PublicEndpoints.IsPublic("GET", "/api/doctor/allDoc"));
        using var t = new TestDb(); Seed(t, "3331110004");
        using var db = t.NewContext(); var c = new DoctorController(db, Mapper, null!);
        Assert.All(c.GetDoc().Result.ResponseData!, d => Assert.Equal("", d.User.Password + d.User.SecurityStamp));
        Assert.False(c.Post(new DoctorDTO { DisplayName = "X", Email = "x@x.pk", Password = "1234567", CountryCode = "92", MobileNumber = "3331110005" }).IsSuccess);
        var r = c.Post(new DoctorDTO { DisplayName = "X", Email = "x@x.pk", Password = "12345678", CountryCode = "92", MobileNumber = "3331110005",
            User = new UserDTO { UserType = "SUPERADMIN", MobileNumber = "3331110006", Password = "evil" } });
        Assert.True(r.IsSuccess, r.Message);
        Assert.Empty(db.Users.Where(u => u.MobileNumber == "3331110006"));
        Assert.Equal("3331110005", db.Users.Single(u => u.Id == db.Doctors.Single(d => d.Email == "x@x.pk").UserId).MobileNumber);
    }
}
