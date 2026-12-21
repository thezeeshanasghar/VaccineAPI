using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Http;
using VaccineAPI;
using VaccineAPI.Controllers;
using VaccineAPI.ModelDTO;
using VaccineAPI.Models;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases
{
    /// <summary>PUT brandamount names rows by id only: a caller may change only its own clinics' prices (DOCTOR_NATIVE_SPEC F1).</summary>
    [Collection("AuthStatics")]
    public class BrandPriceOwnershipTests
    {
        private static void AsCaller(AuthIdentity? id)
        {
            var ctx = new DefaultHttpContext();
            if (id != null) ctx.Items["auth.identity"] = id;
            AuthContext.Accessor = new HttpContextAccessor { HttpContext = ctx };
        }

        /// <summary>A second doctor with one clinic and one price row. Returns (doctorId, rowId).</summary>
        private static (long doc, long row) OtherPractice(StockWorld w)
        {
            using var db = w.NewContext();
            db.BypassInventoryWriterCheck = true;
            var u = new User { MobileNumber = "3222222222", Password = "x", UserType = "DOCTOR", CountryCode = "92" };
            db.Users.Add(u); db.SaveChanges();
            var d = new Doctor { FirstName = "Other", UserId = u.Id };
            db.Doctors.Add(d); db.SaveChanges();
            var c = new Clinic { Name = "Other", DoctorId = d.Id, IsOnline = true };
            db.Clinics.Add(c); db.SaveChanges();
            var ba = new BrandAmount { BrandId = w.BrandId, DoctorId = d.Id, ClinicId = c.Id, SalePrice = 500 };
            db.BrandAmounts.Add(ba); db.SaveChanges();
            return (d.Id, ba.Id);
        }

        private static long Row(StockWorld w, long clinicId)
        {
            using var db = w.NewContext();
            return db.BrandAmounts.Single(b => b.ClinicId == clinicId && b.BrandId == w.BrandId).Id;
        }

        private static decimal Price(StockWorld w, long rowId)
        {
            using var db = w.NewContext();
            return db.BrandAmounts.Single(b => b.Id == rowId).SalePrice;
        }

        private static Response<string> Put(StockWorld w, params (long id, decimal price)[] rows)
        {
            using var db = w.NewContext();
            return new BrandAmountController(db).UpdateAmounts(rows.Select(r => new BrandAmountDTO { Id = r.id, SalePrice = r.price }).ToList())
                .GetAwaiter().GetResult();
        }

        [Fact]
        public void Doctor_changes_own_clinic_prices()
        {
            using var w = new StockWorld();
            var a = Row(w, w.ClinicA); var b = Row(w, w.ClinicB);
            AsCaller(new AuthIdentity { UserId = 1, Role = "DOCTOR", DoctorId = w.DoctorId });
            Assert.True(Put(w, (a, 250), (b, 260)).IsSuccess);
            Assert.Equal(250, Price(w, a)); Assert.Equal(260, Price(w, b));
        }

        [Fact]
        public void One_foreign_row_refuses_the_whole_save()
        {
            using var w = new StockWorld();
            var (_, foreign) = OtherPractice(w);
            var own = Row(w, w.ClinicA);
            AsCaller(new AuthIdentity { UserId = 1, Role = "DOCTOR", DoctorId = w.DoctorId });
            Assert.False(Put(w, (own, 250), (foreign, 1)).IsSuccess);
            Assert.Equal(100, Price(w, own));      // nothing written
            Assert.Equal(500, Price(w, foreign));
        }

        [Fact]
        public void Manager_of_the_practice_may_save()
        {
            using var w = new StockWorld();
            var a = Row(w, w.ClinicA);
            AsCaller(new AuthIdentity { UserId = 9, Role = "MANAGER", DoctorId = w.DoctorId, ManagerId = 3 });
            Assert.True(Put(w, (a, 300)).IsSuccess);
            Assert.Equal(300, Price(w, a));
        }

        [Fact]
        public void Pa_token_is_refused_even_without_PaId_in_the_body()
        {
            using var w = new StockWorld();
            var a = Row(w, w.ClinicA);
            AsCaller(new AuthIdentity { UserId = 7, Role = "PA", DoctorId = w.DoctorId, PaId = 4 });
            Assert.False(Put(w, (a, 1)).IsSuccess);
            Assert.Equal(100, Price(w, a));
        }

        [Fact]
        public void No_token_in_Log_mode_still_saves()
        {
            using var w = new StockWorld();
            var a = Row(w, w.ClinicA);
            var mode = AuthContext.Mode;
            try
            {
                AuthContext.Mode = "Log"; AsCaller(null);
                Assert.True(Put(w, (a, 275)).IsSuccess);
                Assert.Equal(275, Price(w, a));
            }
            finally { AuthContext.Mode = mode; }
        }
    }
}
