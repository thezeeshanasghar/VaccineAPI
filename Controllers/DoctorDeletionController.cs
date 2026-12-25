using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using VaccineAPI.Models;
using VaccineAPI.Services;

namespace VaccineAPI.Controllers
{
    // Doctor asks for their account to be deleted; the super admin approves. Spec: DOCTOR_SIGNUP_DELETE_SPEC.md.
    [Route("api/doctor-deletion")]
    [ApiController]
    public class DoctorDeletionController : ControllerBase
    {
        public const int DueDays = 7;
        private const long OwnerDoctorId = 1;   // the practice that runs the platform
        private readonly Context _db;
        public DoctorDeletionController(Context db) { _db = db; }

        public class Credentials
        {
            public string CountryCode { get; set; } = "";
            public string MobileNumber { get; set; } = "";
            public string Password { get; set; } = "";
        }
        public class RequestView
        {
            public string Name { get; set; } = "";
            public string MobileNumber { get; set; } = "";
            public string CountryCode { get; set; } = "";
            public DateTime DueAt { get; set; }
        }
        public class AdminRow
        {
            public long Id { get; set; }
            public long DoctorId { get; set; }
            public string Status { get; set; } = "";
            public string Name { get; set; } = "";
            public string MobileNumber { get; set; } = "";
            public string CountryCode { get; set; } = "";
            public DateTime RequestedAt { get; set; }
            public DateTime DueAt { get; set; }
            public DateTime? ClosedAt { get; set; }
            public int Clinics { get; set; }
            public int Patients { get; set; }
            public int Assistants { get; set; }
            public int Managers { get; set; }
        }
        public class ApproveBody { public string MobileNumber { get; set; } = ""; }

        // Public: proves the account with mobile + password, sharing the login throttle.
        [HttpPost("request")]
        public Response<RequestView> Ask(Credentials c)
        {
            var doctor = SignIn(c, out var err);
            if (doctor == null) return new Response<RequestView>(false, err, null);
            if (doctor.Id == OwnerDoctorId)
                return new Response<RequestView>(false, "This account can't be deleted here. Contact the admin.", null);

            var open = Open(doctor.Id);
            if (open == null)
            {
                var now = DateTime.UtcNow;
                open = new DoctorDeletionRequest { DoctorId = doctor.Id, RequestedAt = now, DueAt = now.AddDays(DueDays) };
                _db.DoctorDeletionRequests.Add(open);
                _db.SaveChanges();
            }
            return new Response<RequestView>(true, null, new RequestView
            {
                Name = string.IsNullOrWhiteSpace(doctor.DisplayName) ? doctor.FirstName : doctor.DisplayName,
                MobileNumber = doctor.User.MobileNumber, CountryCode = doctor.User.CountryCode, DueAt = open.DueAt
            });
        }

        [HttpPost("cancel")]
        public Response<string> Cancel(Credentials c)
        {
            var doctor = SignIn(c, out var err);
            if (doctor == null) return new Response<string>(false, err, null);
            foreach (var r in _db.DoctorDeletionRequests
                         .Where(x => x.DoctorId == doctor.Id && x.Status == DoctorDeletionRequest.Pending).ToList())
            {
                r.Status = DoctorDeletionRequest.Cancelled;
                r.ClosedAt = DateTime.UtcNow;
                r.ClosedByUserId = doctor.UserId;
            }
            _db.SaveChanges();
            return new Response<string>(true, "Your account will be kept.", null);
        }

        [AdminOnly]
        [HttpGet]
        public Response<List<AdminRow>> List([FromQuery] string status = DoctorDeletionRequest.Pending)
        {
            var requests = _db.DoctorDeletionRequests.AsNoTracking().Where(r => r.Status == status).ToList();
            var ids = requests.Select(r => r.DoctorId).ToList();
            var doctors = _db.Doctors.AsNoTracking().Include(d => d.User).Where(d => ids.Contains(d.Id)).ToDictionary(d => d.Id);
            var rows = new List<AdminRow>();
            foreach (var r in requests)
            {
                doctors.TryGetValue(r.DoctorId, out var d);
                bool erased = r.Status == DoctorDeletionRequest.Done;
                rows.Add(new AdminRow
                {
                    Id = r.Id, DoctorId = r.DoctorId, Status = r.Status, RequestedAt = r.RequestedAt, DueAt = r.DueAt, ClosedAt = r.ClosedAt,
                    Name = d == null ? "" : string.IsNullOrWhiteSpace(d.DisplayName) ? d.FirstName : d.DisplayName,
                    MobileNumber = erased || d == null ? "" : d.User.MobileNumber,
                    CountryCode = erased || d == null ? "" : d.User.CountryCode,
                    Clinics = _db.Clinics.Count(x => x.DoctorId == r.DoctorId),
                    Patients = _db.Childs.Count(x => x.Clinic.DoctorId == r.DoctorId),
                    Assistants = _db.PersonalAssistant.Count(x => x.DoctorId == r.DoctorId && x.IsActive),
                    Managers = _db.Manager.Count(x => x.DoctorId == r.DoctorId && x.IsActive)
                });
            }
            return new Response<List<AdminRow>>(true, null, status == DoctorDeletionRequest.Pending
                ? rows.OrderBy(r => r.RequestedAt).ToList()
                : rows.OrderByDescending(r => r.ClosedAt).ToList());
        }

        [AdminOnly]
        [HttpPost("{id}/approve")]
        public Response<string> Approve(long id, ApproveBody body)
        {
            string email, name;
            long userId;
            using (var tx = _db.Database.BeginTransaction())
            {
                var r = _db.DoctorDeletionRequests.FirstOrDefault(x => x.Id == id);
                if (r == null || r.Status != DoctorDeletionRequest.Pending)
                    return new Response<string>(false, "This request is no longer open. Refresh the list.", null);
                if (r.DoctorId == OwnerDoctorId)
                    return new Response<string>(false, "This account can't be deleted here.", null);
                var doctor = _db.Doctors.Include(d => d.User).FirstOrDefault(d => d.Id == r.DoctorId);
                if (doctor == null || doctor.User == null)
                    return new Response<string>(false, "Doctor not found.", null);
                if (PhoneRules.Check(doctor.User.CountryCode, body.MobileNumber, out var typed) != null || typed != doctor.User.MobileNumber)
                    return new Response<string>(false, "That is not this doctor's mobile number.", null);

                email = doctor.Email;
                name = string.IsNullOrWhiteSpace(doctor.DisplayName) ? doctor.FirstName : doctor.DisplayName;
                userId = doctor.UserId;
                DoctorEraser.Erase(_db, doctor, doctor.User);
                r.Status = DoctorDeletionRequest.Done;
                r.ClosedAt = DateTime.UtcNow;
                r.ClosedByUserId = AuthContext.Current?.UserId;
                _db.SaveChanges();
                tx.Commit();
            }
            AuthDirectory.Forget('U', userId);
            // Only after the commit, so nobody is told about a deletion that failed.
            var mailErr = UserEmail.SendEmail(email,
                "Hi " + name + ",\n\nYour Vaccination Centre doctor account has been deleted, as you asked.\n"
                + "Your name, mobile number, email, password and photo are erased. Your patients' vaccination records and past invoices are kept.\n\n"
                + "You can create a new account at any time: https://doctor.vaccinationcentre.com/signup",
                "Your doctor account has been deleted", sender: EmailSenderResolver.Resolve(null, _db));
            return new Response<string>(true, mailErr == null ? "Account deleted. The doctor has been emailed."
                : "Account deleted, but the email could not be sent. Please tell the doctor.", null);
        }

        private DoctorDeletionRequest? Open(long doctorId) =>
            _db.DoctorDeletionRequests.FirstOrDefault(x => x.DoctorId == doctorId && x.Status == DoctorDeletionRequest.Pending);

        private Doctor? SignIn(Credentials c, out string err)
        {
            err = "Wrong mobile number or password.";
            if (string.IsNullOrWhiteSpace(c.MobileNumber) || string.IsNullOrEmpty(c.Password)) return null;
            if (PhoneRules.Check(c.CountryCode, c.MobileNumber, out var mobile) != null) return null;
            string key = "u:" + c.CountryCode + mobile;
            if (LoginThrottle.IsBlocked(key)) { err = "Too many failed attempts. Please try again in 15 minutes."; return null; }
            var user = _db.Users.FirstOrDefault(u => u.UserType == "DOCTOR" && u.CountryCode == c.CountryCode
                && u.MobileNumber == mobile && u.Password == c.Password);
            var doctor = user == null ? null : _db.Doctors.Include(d => d.User).FirstOrDefault(d => d.UserId == user.Id);
            if (doctor == null) { LoginThrottle.Fail(key); return null; }
            LoginThrottle.Success(key);
            return doctor;
        }
    }
}
