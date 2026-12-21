using System.Collections.Generic;
using System.Linq;
using AutoMapper;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using VaccineAPI;
using VaccineAPI.Controllers;
using VaccineAPI.ModelDTO;
using VaccineAPI.Models;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases
{
    /// <summary>doctorschedule writes name rows by id: a caller may change only its own doctor's template.</summary>
    [Collection("AuthStatics")]
    public class DoctorScheduleOwnershipTests
    {
        private static readonly IMapper Mapper = new MapperConfiguration(c => c.AddProfile<AutoMapperProfile>()).CreateMapper();

        private static void AsCaller(AuthIdentity? id)
        {
            var ctx = new DefaultHttpContext();
            if (id != null) ctx.Items["auth.identity"] = id;
            AuthContext.Accessor = new HttpContextAccessor { HttpContext = ctx };
        }

        private static AuthIdentity Doc(StockWorld w) => new AuthIdentity { UserId = 1, Role = "DOCTOR", DoctorId = w.DoctorId };

        /// <summary>One template row for world's doctor and one for another doctor, both on Dose1.</summary>
        private static (long other, long mine, long theirs) Rows(StockWorld w)
        {
            using var db = w.NewContext();
            var u = new User { MobileNumber = "3222222222", Password = "x", UserType = "DOCTOR", CountryCode = "92" };
            db.Users.Add(u); db.SaveChanges();
            var d = new Doctor { FirstName = "Other", UserId = u.Id };
            db.Doctors.Add(d); db.SaveChanges();
            var mine = new DoctorSchedule { DoctorId = w.DoctorId, DoseId = w.Dose1Id, GapInDays = 42, IsActive = true };
            var theirs = new DoctorSchedule { DoctorId = d.Id, DoseId = w.Dose1Id, GapInDays = 42, IsActive = true };
            db.DoctorSchedules.AddRange(mine, theirs); db.SaveChanges();
            return (d.Id, mine.Id, theirs.Id);
        }

        private static DoctorSchedule Get(StockWorld w, long id)
        {
            using var db = w.NewContext();
            return db.DoctorSchedules.Single(x => x.Id == id);
        }

        private static Response<List<DoctorSchedule>> Put(StockWorld w, params DoctorSchedule[] rows)
        {
            using var db = w.NewContext();
            return new DoctorScheduleController(db, Mapper).Put(rows.ToList());
        }

        [Fact]
        public void Doctor_edits_own_template()
        {
            using var w = new StockWorld();
            var (_, mine, _) = Rows(w);
            AsCaller(Doc(w));
            Assert.True(Put(w, new DoctorSchedule { Id = mine, DoseId = w.Dose1Id, DoctorId = w.DoctorId, GapInDays = 70, IsActive = false }).IsSuccess);
            var r = Get(w, mine);
            Assert.Equal(70, r.GapInDays); Assert.False(r.IsActive);
        }

        [Fact]
        public void One_foreign_row_refuses_the_whole_put()
        {
            using var w = new StockWorld();
            var (_, mine, theirs) = Rows(w);
            AsCaller(Doc(w));
            // The body claims the caller's DoctorId on both rows; the second row is really another doctor's.
            Assert.False(Put(w,
                new DoctorSchedule { Id = mine, DoseId = w.Dose1Id, DoctorId = w.DoctorId, GapInDays = 70, IsActive = true },
                new DoctorSchedule { Id = theirs, DoseId = w.Dose1Id, DoctorId = w.DoctorId, GapInDays = 1, IsActive = false }).IsSuccess);
            Assert.Equal(42, Get(w, mine).GapInDays);
            Assert.Equal(42, Get(w, theirs).GapInDays);
            Assert.True(Get(w, theirs).IsActive);
        }

        [Fact]
        public void Post_for_another_doctor_is_refused()
        {
            using var w = new StockWorld();
            var (other, _, _) = Rows(w);
            AsCaller(Doc(w));
            using var db = w.NewContext();
            var res = new DoctorScheduleController(db, Mapper).Post(new[] { new DoctorScheduleDTO { DoseId = w.Dose2Id, DoctorId = other, GapInDays = 7, IsActive = true } });
            Assert.False(res.IsSuccess);
            using var db2 = w.NewContext();
            Assert.False(db2.DoctorSchedules.Any(x => x.DoctorId == other && x.DoseId == w.Dose2Id));
        }

        [Fact]
        public void Post_for_own_doctor_adds()
        {
            using var w = new StockWorld();
            Rows(w);
            AsCaller(Doc(w));
            using var db = w.NewContext();
            var res = new DoctorScheduleController(db, Mapper).Post(new[] { new DoctorScheduleDTO { DoseId = w.Dose2Id, DoctorId = w.DoctorId, GapInDays = 7, IsActive = true } });
            Assert.True(res.IsSuccess);
            using var db2 = w.NewContext();
            Assert.True(db2.DoctorSchedules.Any(x => x.DoctorId == w.DoctorId && x.DoseId == w.Dose2Id));
        }

        [Fact]
        public void Delete_of_another_doctors_row_is_refused()
        {
            using var w = new StockWorld();
            var (_, _, theirs) = Rows(w);
            AsCaller(Doc(w));
            using (var db = w.NewContext())
                Assert.IsType<JsonResult>(new DoctorScheduleController(db, Mapper).Delete(theirs).GetAwaiter().GetResult());
            using var db2 = w.NewContext();
            Assert.True(db2.DoctorSchedules.Any(x => x.Id == theirs));
        }

        [Fact]
        public void Delete_of_own_row_works()
        {
            using var w = new StockWorld();
            var (_, mine, _) = Rows(w);
            AsCaller(Doc(w));
            using (var db = w.NewContext())
                Assert.IsType<NoContentResult>(new DoctorScheduleController(db, Mapper).Delete(mine).GetAwaiter().GetResult());
            using var db2 = w.NewContext();
            Assert.False(db2.DoctorSchedules.Any(x => x.Id == mine));
        }

        [Fact]
        public void No_token_in_Log_mode_still_saves()
        {
            using var w = new StockWorld();
            var (_, mine, _) = Rows(w);
            var mode = AuthContext.Mode;
            try
            {
                AuthContext.Mode = "Log"; AsCaller(null);
                Assert.True(Put(w, new DoctorSchedule { Id = mine, DoseId = w.Dose1Id, DoctorId = w.DoctorId, GapInDays = 56, IsActive = true }).IsSuccess);
                Assert.Equal(56, Get(w, mine).GapInDays);
            }
            finally { AuthContext.Mode = mode; }
        }
    }
}
