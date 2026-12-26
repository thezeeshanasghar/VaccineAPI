using System;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using VaccineAPI.Models;

namespace VaccineAPI.Controllers
{
    public class AlertTextDTO
    {
        public string WhatsApp { get; set; } = "";
        public string Sms { get; set; } = "";
        public string CountryCode { get; set; } = "";
        public string MobileNumber { get; set; } = "";
        public bool HasApp { get; set; }
    }

    // Ready-made reminder texts for Vaccine.pk patients, so VacDoc and the native apps always send the same words.
    // The text holds a parent's password and sign-in link: a staff token is required in EVERY Auth mode
    // (CallerGuard and [Owns] let a caller with no token through while Auth:Mode is Log).
    [Route("api/[controller]")]
    [ApiController]
    public class AlertTextController : ControllerBase
    {
        private readonly Context _db;
        private readonly IConfiguration _config;

        public AlertTextController(Context db, IConfiguration config)
        {
            _db = db;
            _config = config;
        }

        private string LinkLoginSecret() =>
            _config["LinkLogin:Secret"] ?? Environment.GetEnvironmentVariable("LinkLoginSecret") ?? "";

        // Null when the caller may message this patient's parent, else the reason to show.
        private string? Refusal(Child? child)
        {
            var id = AuthContext.Current;
            if (id == null) return "Please sign out and sign in again.";
            bool staff = id.Role == "DOCTOR" || id.Role == "PA" || id.Role == "MANAGER" || id.Role == "SUPERADMIN";
            if (!staff || child == null || !CallerGuard.OwnsChild(_db, child.Id)) return "Not authorized for this patient.";
            if (id.Role == "PA" && !_db.PaAccess.Any(a => a.PersonalAssistantId == id.PaId && a.ClinicId == child.ClinicId))
                return "Not authorized for this clinic.";
            if (!PatientBrand.IsVaccinePk(child.Clinic?.DoctorId)) return "This message is for Vaccine.pk patients only.";
            return null;
        }

        private Child? FindChild(long childId) =>
            _db.Childs.Include(c => c.Clinic).Include(c => c.User).FirstOrDefault(c => c.Id == childId);

        private AlertTextDTO Build(Child child, string line, bool followUp)
        {
            bool hasApp = PatientBrand.HasVaccinePkApp(_db, child.UserId);
            string url = LinkLoginToken.ChildPageUrl(followUp ? "followup" : "vaccine", child.Id,
                LinkLoginToken.Generate(child.UserId, child.Id, LinkLoginSecret()));
            return new AlertTextDTO
            {
                WhatsApp = AlertText.WhatsApp(line, followUp, child.Name, url, child.User, hasApp),
                Sms = AlertText.Sms(line, url, child.User, hasApp),
                CountryCode = child.User?.CountryCode ?? "",
                MobileNumber = child.User?.MobileNumber ?? "",
                HasApp = hasApp
            };
        }

        // Doses due on the picked day: same filter as Schedule/doses-for-child.
        [HttpGet("vaccine/{childId}")]
        public Response<AlertTextDTO> Vaccine(long childId, DateTime? date = null)
        {
            var child = FindChild(childId);
            var no = Refusal(child);
            if (no != null) return new Response<AlertTextDTO>(false, no, null);

            DateTime day = date?.Date ?? Pkt.Today();
            var doses = _db.Schedules
                .Where(s => s.ChildId == childId && s.IsDone != true && s.IsSkip != true && s.Date.Date == day)
                .OrderBy(s => s.Date).Select(s => s.Dose.Name).ToList();
            if (doses.Count == 0)
                return new Response<AlertTextDTO>(false, "No doses due on " + AlertText.Day(day) + ".", null);

            return new Response<AlertTextDTO>(true, null,
                Build(child!, AlertText.VaccineLine(child!.Name, doses, day, Pkt.Today()), false));
        }

        [HttpGet("followup/{followUpId}")]
        public Response<AlertTextDTO> FollowUp(long followUpId)
        {
            var f = _db.FollowUps.AsNoTracking().Where(x => x.Id == followUpId)
                .Select(x => new { x.ChildId, x.NextVisitDate }).FirstOrDefault();
            var child = f == null ? null : FindChild(f.ChildId);
            var no = Refusal(child);
            if (no != null) return new Response<AlertTextDTO>(false, no, null);

            DateTime? next = f!.NextVisitDate;
            if (next == null) return new Response<AlertTextDTO>(false, "No next visit date on this follow-up.", null);
            return new Response<AlertTextDTO>(true, null,
                Build(child!, AlertText.FollowUpLine(child!.Name, next.Value, Pkt.Today()), true));
        }
    }
}
