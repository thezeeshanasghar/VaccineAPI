using System;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using VaccineAPI.Models;

namespace VaccineAPI.Controllers
{
    public class AppLoginDTO
    {
        public string Name { get; set; } = "";
        public string CountryCode { get; set; } = "";
        public string MobileNumber { get; set; } = "";
        public string Email { get; set; } = "";
        public string WhatsApp { get; set; } = "";
        public DateTime? WhatsAppOpenedAt { get; set; }
        public DateTime? EmailSentAt { get; set; }
    }

    // "Send app login" (SEND_APP_LOGIN_SPEC.md): record link, app link, ID and password, on demand.
    // Goes only to the number and email on file; no route takes an address. Never log the text.
    [Route("api/child")]
    [ApiController]
    public class AppLoginController : ControllerBase
    {
        private readonly Context _db;
        private readonly IConfiguration _config;

        public AppLoginController(Context db, IConfiguration config)
        {
            _db = db;
            _config = config;
        }

        private Child? FindChild(long id) =>
            _db.Childs.AsNoTracking().Include(c => c.User).Include(c => c.Clinic).ThenInclude(c => c.Doctor).ThenInclude(d => d.User)
                .FirstOrDefault(c => c.Id == id);

        private string? Refusal(Child? child)
        {
            var no = StaffGuard.Refusal(_db, child);
            if (no != null) return no;
            var id = AuthContext.Current;
            if (id.Role == "PA" && !_db.PaPermissions.Any(p => p.PaId == id.PaId && p.SendSmsPatient))
                return "Your doctor has not given you permission to message patients.";
            if (string.IsNullOrWhiteSpace(child!.User?.MobileNumber) || string.IsNullOrWhiteSpace(child.User.Password))
                return "This patient has no login. Please check the mobile number in Edit.";
            return null;
        }

        private string NewToken(Child child) => LinkLoginToken.Generate(child.UserId, child.Id,
            _config["LinkLogin:Secret"] ?? Environment.GetEnvironmentVariable("LinkLoginSecret") ?? "");

        // The stamps are extra: a missing table (SQL not run yet) must never stop the login going out.
        private DateTime? LastSent(long childId, string channel)
        {
            try
            {
                return _db.AppLoginSent.AsNoTracking().Where(s => s.ChildId == childId && s.Channel == channel)
                    .OrderByDescending(s => s.SentAt).FirstOrDefault()?.SentAt;
            }
            catch (Exception e)
            {
                Console.WriteLine("App login stamp not read: " + e.GetType().Name);
                return null;
            }
        }

        private DateTime Stamp(long childId, string channel)
        {
            var row = new AppLoginSent { ChildId = childId, Channel = channel, SentByUserId = AuthContext.Current.UserId };
            try
            {
                _db.AppLoginSent.Add(row);
                _db.SaveChanges();
            }
            catch (Exception e)
            {
                _db.Entry(row).State = EntityState.Detached;
                Console.WriteLine("App login stamp not saved: " + e.GetType().Name);
            }
            return row.SentAt;
        }

        [HttpGet("{id}/app-login")]
        public Response<AppLoginDTO> Get(long id)
        {
            var child = FindChild(id);
            var no = Refusal(child);
            if (no != null) return new Response<AppLoginDTO>(false, no, null);

            string url = LinkLoginToken.ChildPageUrl("vaccine", child!.Id, NewToken(child));
            return new Response<AppLoginDTO>(true, null, new AppLoginDTO
            {
                Name = AppLoginText.Name(child.Name),
                CountryCode = child.User.CountryCode ?? "",
                MobileNumber = child.User.MobileNumber,
                Email = (child.Email ?? "").Trim(),
                WhatsApp = AppLoginText.WhatsApp(child.Name, url, child.User, PatientBrand.IsVaccinePk(child.Clinic?.DoctorId), child.Clinic?.PhoneNumber),
                WhatsAppOpenedAt = LastSent(id, AppLoginSent.WhatsApp),
                EmailSentAt = LastSent(id, AppLoginSent.Email)
            });
        }

        // Returns the time to show as "Opened". We cannot see whether staff pressed send in WhatsApp.
        [HttpPost("{id}/app-login/whatsapp")]
        public Response<DateTime?> WhatsAppOpened(long id)
        {
            var no = Refusal(FindChild(id));
            if (no != null) return new Response<DateTime?>(false, no, null);
            return new Response<DateTime?>(true, null, Stamp(id, AppLoginSent.WhatsApp));
        }

        [HttpPost("{id}/app-login/email")]
        public Response<DateTime?> SendEmail(long id)
        {
            var child = FindChild(id);
            var no = Refusal(child);
            if (no != null) return new Response<DateTime?>(false, no, null);
            if (string.IsNullOrWhiteSpace(child!.Email)) return new Response<DateTime?>(false, "No email saved for this patient.", null);
            if (LastSent(id, AppLoginSent.Email) > DateTime.UtcNow.AddSeconds(-60))
                return new Response<DateTime?>(false, "This email was sent less than a minute ago.", null);

            if (UserEmail.AppLoginEmail(child, NewToken(child), _db) != null)
                return new Response<DateTime?>(false, "The email could not be sent. Check the address in Edit, or use WhatsApp.", null);
            return new Response<DateTime?>(true, null, Stamp(id, AppLoginSent.Email));
        }
    }
}
