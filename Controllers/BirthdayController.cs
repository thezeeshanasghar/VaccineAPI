using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AutoMapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using VaccineAPI.ModelDTO;
using VaccineAPI.Models;
using System.Text;
using iTextSharp.text;
using iTextSharp.text.pdf;
using System.Globalization;
using CsvHelper;

namespace VaccineAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
    [Owns(OwnerKind.Doctor, "doctorId")]
    [Owns(OwnerKind.Clinic, "clinicId", "OnlineClinicId")]
    [Owns(OwnerKind.Child, "childId")]
    [Owns(OwnerKind.Pa, "paId")]
    public class BirthdayController : ControllerBase
    {
        private readonly Context _db;
        private readonly IMapper _mapper;
        private readonly IWebHostEnvironment _host;

        public BirthdayController(Context context, IMapper mapper, IWebHostEnvironment host)
        {
            _db = context;
            _mapper = mapper;
            _host = host;
        }

        // A "milestone" is a real, currently-pending dose (not done, not skipped) whose due
        // date falls in the week surrounding this birthday — same IsDone/IsSkip predicate the
        // due-alert uses (GetRawAlertSchedules), so this never invents a milestone the schedule
        // doesn't actually have. Returns null when there's nothing genuinely due around today,
        // so BirthdayEmail simply omits the milestone line rather than showing a wrong one.
        private static string BuildMilestoneNote(Child child, int age, DateTime today, Context db)
        {
            var nearbyDose = db.Schedules
                .Include(s => s.Dose)
                .Where(s => s.ChildId == child.Id
                    && s.IsDone != true
                    && s.IsSkip != true
                    && s.Date.Date >= today.AddDays(-3)
                    && s.Date.Date <= today.AddDays(3))
                .OrderBy(s => Math.Abs((s.Date.Date - today).Days))
                .FirstOrDefault();

            if (nearbyDose == null)
                return null;

            string whenPhrase = nearbyDose.Date.Date == today
                ? "today"
                : nearbyDose.Date.Date > today
                    ? $"on {nearbyDose.Date:dd MMM}"
                    : $"was due {nearbyDose.Date:dd MMM}";

            return $"Turning {age} is also around when <b>{nearbyDose.Dose.Name.Trim()}</b> is {whenPhrase} — no action needed today, just something to keep in mind.";
        }

        // Email tick on birthday-alert.page: stamp the children a birthday email went to.
        // Never fails the send.
        private void StampBirthdayEmailSent(List<long> childIds)
        {
            if (childIds == null || childIds.Count == 0) return;
            try
            {
                var now = DateTime.UtcNow;
                foreach (var c in _db.Childs.Where(x => childIds.Contains(x.Id)).ToList())
                    c.BirthdayEmailSentAt = now;
                _db.SaveChanges();
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error stamping BirthdayEmailSentAt: " + ex.Message);
            }
        }

        [HttpGet("birthdaymail/{childId}")]
        public Response<object> SendBirthdayEmailByChildId(long childId)
        {
            try
            {
                var child = _db.Childs
                    .Include(c => c.User)
                    .Include(c => c.Clinic)
                        .ThenInclude(c => c.Doctor)
                    .FirstOrDefault(c => c.Id == childId);

                if (child == null)
                {
                    return new Response<object>(false, "Child not found.", null);
                }

                if (string.IsNullOrEmpty(child.Email))
                {
                    return new Response<object>(false, "No email address found for the child.", null);
                }

                var today = Pkt.Today();
                var age = today.Year - child.DOB.Year;
                string milestoneNote = BuildMilestoneNote(child, age, today, _db);

                try
                {
                    UserEmail.BirthdayEmail(child, age, GetOrdinalSuffix(age), milestoneNote, _host.ContentRootPath, _db);
                    StampBirthdayEmailSent(new List<long> { child.Id });

                    return new Response<object>(true,
                        "Birthday email sent successfully.",
                        new
                        {
                            ChildId = child.Id,
                            Name = child.Name,
                            Email = child.Email,
                            Age = age,
                            ClinicName = child.Clinic.Name
                        });
                }
                catch (Exception ex)
                {
                    return new Response<object>(
                        false,
                        $"Failed to send birthday email: {ex.Message}",
                        new { ChildId = child.Id, Name = child.Name }
                    );
                }
            }
            catch (Exception ex)
            {
                return new Response<object>(
                    false,
                    $"Error processing birthday email: {ex.Message}",
                    null
                );
            }
        }

        [HttpGet("birthdaymail/bulk/{doctorId}")]
        public Response<object> SendBulkBirthdayEmails(long doctorId)
        {
            try
            {
                var today = Pkt.Today();
                var children = _db
                    .Childs.Include(c => c.User)
                    .Include(c => c.Clinic)
                    .ThenInclude(c => c.Doctor)
                    .Where(c =>
                        c.DOB.Month == today.Month
                        && c.DOB.Day == today.Day
                        && c.Clinic.DoctorId == doctorId
                        && c.IsInactive == false
                        && !string.IsNullOrEmpty(c.Email)
                    )
                    .ToList();

                if (!children.Any())
                {
                    return new Response<object>(false, "No birthdays found for today.", null);
                }

                var emailsSent = new List<object>();
                var emailedChildIds = new List<long>();

                foreach (var child in children)
                {
                    var age = today.Year - child.DOB.Year;
                    string milestoneNote = BuildMilestoneNote(child, age, today, _db);

                    try
                    {
                        UserEmail.BirthdayEmail(child, age, GetOrdinalSuffix(age), milestoneNote, _host.ContentRootPath, _db);
                        emailedChildIds.Add(child.Id);

                        emailsSent.Add(
                            new
                            {
                                ChildId = child.Id,
                                Name = child.Name,
                                Email = child.Email,
                                Age = age,
                                ClinicName = child.Clinic.Name,
                            }
                        );
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Failed to send email to {child.Name}: {ex.Message}");
                    }
                }

                if (!emailsSent.Any())
                {
                    return new Response<object>(false, "No emails were sent.", null);
                }

                StampBirthdayEmailSent(emailedChildIds);

                return new Response<object>(
                    true,
                    "Bulk birthday emails sent successfully.",
                    emailsSent
                );
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error in SendBulkBirthdayEmails: " + ex.Message);
                return new Response<object>(
                    false,
                    "An error occurred while processing the request.",
                    null
                );
            }
        }

        [HttpGet("export-birthdays-csv")]
        public IActionResult ExportBirthdaysToCsv([FromQuery(Name = "arr[]")] long[] arr)
        {
            try
            {
                if (arr == null || !arr.Any())
                {
                    return BadRequest("No child IDs provided.");
                }
                List<Child> allChildren = new List<Child>();
                foreach (long id in arr)
                {
                    var children = _db
                        .Childs.Where(f => f.Id == id)
                        .Include(c => c.User)
                        .Include(c => c.Clinic)
                        .ThenInclude(c => c.Doctor)
                        .Where(c =>
                            c.Id == id && !string.IsNullOrEmpty(c.Email)
                        )
                        .ToList();

                    allChildren.AddRange(children);
                }
                if (!allChildren.Any())
                {
                    return NotFound("No children found for the provided IDs.");
                }
                var stream = new MemoryStream();
                using (var writeFile = new StreamWriter(stream, Encoding.UTF8, 512, true))
                {
                    var csv = new CsvWriter(writeFile, CultureInfo.InvariantCulture);
                    var birthdayCsvData = allChildren.Select(c => new BirthdayCsvDTO
                    {
                        ChildName = c.Name ?? "N/A",
                        FatherName = c.FatherName ?? "N/A",
                        DOB = c.DOB.ToString("yyyy-MM-dd") ?? "N/A",
                        ClinicName = c.Clinic?.Name ?? "N/A",
                        DoctorName = c.Clinic?.Doctor?.DisplayName ?? "N/A",
                        Age = Pkt.Today().Year - c.DOB.Year,
                        Phone = c.User?.MobileNumber ?? "N/A",
                        Email = c.Email ?? "N/A",
                    });
                    csv.WriteRecords(birthdayCsvData);
                }
                stream.Position = 0;
                return File(stream, "application/octet-stream", "Birthdays.csv");
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error exporting birthdays to CSV: " + ex.Message);
                return StatusCode(500, "An error occurred while generating the CSV file.");
            }
        }

        // Single-clinic-scoped birthday alert fetch, used by the clinic filter on
        // birthday-alert.page.ts (one request per accessible clinic, merged client-side —
        // same pattern as ScheduleController/FollowUpController's clinic-alert endpoints).
        [HttpGet("clinic-alert/{OnlineClinicId}")]
        public Response<IEnumerable<ChildDTO>> GetBirthdayAlertByClinic(DateTime inputDate, long OnlineClinicId, long? paId = null, long? doctorId = null)
        {
            if (!ClinicAccessGuard.CallerOwnsClinic(_db, OnlineClinicId, paId, doctorId))
            {
                return new Response<IEnumerable<ChildDTO>>(false, "Not authorized for this clinic.", null);
            }

            List<Child> childs = _db
                .Childs.Include(c => c.User)
                .Include(c => c.Clinic)
                .ThenInclude(cl => cl.Doctor)
                .Where(c =>
                    c.DOB.Month == inputDate.Month
                    && c.DOB.Day == inputDate.Day
                    && c.ClinicId == OnlineClinicId
                    && c.IsInactive == false
                )
                .ToList();

            IEnumerable<ChildDTO> childDTOs = _mapper.Map<IEnumerable<ChildDTO>>(childs);

            return new Response<IEnumerable<ChildDTO>>(true, null, childDTOs);
        }

        [HttpGet("{doctorId}")]
        public Response<IEnumerable<ChildDTO>> GetBirthdayAlertByDoctor(DateTime inputDate,long doctorId)
        {
            List<Child> childs = _db
                .Childs.Include(c => c.User)
                .Include(c => c.Clinic)
                .ThenInclude(cl => cl.Doctor)
                .Where(c =>
                    c.DOB.Month == inputDate.Month
                    && c.DOB.Day == inputDate.Day
                    && c.Clinic.DoctorId == doctorId 
                    && c.IsInactive == false 
                )
                .ToList();

            IEnumerable<ChildDTO> childDTOs = _mapper.Map<IEnumerable<ChildDTO>>(childs);

            return new Response<IEnumerable<ChildDTO>>(true, null, childDTOs);
        }

        // Fresh per-channel birthday stamps for one child (read before a send).
        [HttpGet("{childId}/alert-status")]
        public Response<object> GetBirthdayAlertStatus(long childId)
        {
            var c = _db.Childs.AsNoTracking().Where(x => x.Id == childId)
                .Select(x => new { x.Id, x.LastBirthdayAlertSentAt, x.BirthdayEmailSentAt, x.BirthdaySmsSentAt, x.BirthdayCallAt }).FirstOrDefault();
            if (c == null) return new Response<object>(false, "Child not found.", null);
            return new Response<object>(true, null, c);
        }

        // Persists "birthday WhatsApp wish sent" for this year, so the tick badge on
        // birthday-alert.page.ts survives reload/logout-login. Annual, not one-time — the
        // frontend only treats the tick as current if LastBirthdayAlertSentAt falls within
        // the current year, so it naturally resets each birthday with no reset job needed.
        [HttpPost("{childId}/mark-alert-sent")]
        // channel: whatsapp (default, old clients), sms or call.
        public Response<object> MarkBirthdayAlertSent(long childId, string channel = "whatsapp")
        {
            var child = _db.Childs.FirstOrDefault(c => c.Id == childId);
            if (child == null)
            {
                return new Response<object>(false, "Child not found.", null);
            }
            var now = DateTime.UtcNow;
            switch ((channel ?? "").ToLowerInvariant())
            {
                case "sms": child.BirthdaySmsSentAt = now; break;
                case "call": child.BirthdayCallAt = now; break;
                default: child.LastBirthdayAlertSentAt = now; break;
            }
            _db.SaveChanges();
            return new Response<object>(true, null, new { child.Id, child.LastBirthdayAlertSentAt, child.BirthdaySmsSentAt, child.BirthdayCallAt, child.BirthdayEmailSentAt });
        }

        private static List<Child> GetBirthdayAlertData(int GapDays,long OnlineClinicId,Context db)
        {
            return db
                .Childs.Where(x =>
                    x.DOB.Date == Pkt.Today() && x.IsInactive.HasValue.Equals(false)
                )
                .ToList<Child>();
        }

        private static string GetOrdinalSuffix(int number)
        {
            var lastDigit = number % 10;
            if (number >= 11 && number <= 13)
                return "th";

            return lastDigit switch
            {
                1 => "st",
                2 => "nd",
                3 => "rd",
                _ => "th"
            };
        }
    }
}
