using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AutoMapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using VaccineAPI.ModelDTO;
using VaccineAPI.Models;

namespace VaccineAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class DoctorController : ControllerBase
    {
        private readonly Context _db;
        private readonly IMapper _mapper;

        private readonly IWebHostEnvironment _host;
        public DoctorController(Context context, IMapper mapper, IWebHostEnvironment host)
        {
            _db = context;
            _mapper = mapper;
            _host = host;
        }


        [HttpGet]
        public async Task<Response<List<DoctorDTO>>> GetAll()
        {
            var list = await _db.Doctors.OrderBy(x => x.Id).ToListAsync();
            List<DoctorDTO> listDTO = _mapper.Map<List<DoctorDTO>>(list);

            return new Response<List<DoctorDTO>>(true, null, listDTO);
        }

        [HttpGet("{id}")]
        public async Task<Response<DoctorDTO>> GetSingle(long id)
        {

            var dbdoctor = await _db.Doctors.Where(x => x.Id == id).Include(x => x.User).Include(x => x.Clinics).FirstOrDefaultAsync();
            DoctorDTO doctorDTO = _mapper.Map<DoctorDTO>(dbdoctor);

            if (dbdoctor == null)
                return new Response<DoctorDTO>(false, "Not Found", null);
            doctorDTO.MobileNumber = dbdoctor.User.MobileNumber;

            return new Response<DoctorDTO>(true, null, doctorDTO);

        }

        [HttpGet("user/{id}")]
        public async Task<Response<DoctorDTO>> GetSinglebyuser(long id)
        {

            var dbdoctor = await _db.Doctors.Where(x => x.UserId == id).Include(x => x.User).Include(x => x.Clinics).FirstOrDefaultAsync();
            DoctorDTO doctorDTO = _mapper.Map<DoctorDTO>(dbdoctor);

            if (dbdoctor == null)
                return new Response<DoctorDTO>(false, "Not Found", null);
            doctorDTO.MobileNumber = dbdoctor.User.MobileNumber;

            return new Response<DoctorDTO>(true, null, doctorDTO);

        }

        [HttpGet("{id}/clinics")]
        public Response<IEnumerable<ClinicDTO>> GetAllClinicsOfaDoctor(int id)
        {
            var doctor = _db.Doctors.Include(x => x.Clinics).Include(x => x.Childs).FirstOrDefault(c => c.Id == id);
            if (doctor == null)
                return new Response<IEnumerable<ClinicDTO>>(false, "Doctor not found", null);
            else
            {
                var dbClinics = _db.Clinics.Include(x => x.Childs).Where(x => x.DoctorId == doctor.Id).ToList();
                // var dbClinics = doctor.Clinics.ToList();
                List<ClinicDTO> clinicDTOs = new List<ClinicDTO>();
                foreach (var clinic in dbClinics)
                {
                    ClinicDTO clinicDTO = _mapper.Map<ClinicDTO>(clinic);
                    clinicDTO.childrenCount = clinic.Childs.Count();
                    clinicDTOs.Add(clinicDTO);
                }
                //var clinicDTOs = Mapper.Map<List<ClinicDTO>>(dbClinics);
                return new Response<IEnumerable<ClinicDTO>>(true, null, clinicDTOs);
            }
        }

        [HttpGet("/forget/{email}")]
        public ActionResult<DoctorDTO> GetDoctorDetailsByEmail(string email)
        {

            var doctor = _db.Doctors.FirstOrDefault(d => d.Email == email);
            if (doctor == null)
            {
                return NotFound();
            }
            var userDetails = _db.Users.FirstOrDefault(u => u.Id == doctor.UserId);
            if (userDetails != null)
            {

                var body = "Hi " + doctor.FirstName + ",\n"
                + "Welcome to vaccinationcentre.com\n\n"
                + "Your account credentials are:\n"
                + "ID/Mobile Number: " + userDetails.MobileNumber + "\n"
                + "Password: " + userDetails.Password + "\n"
                + "Web Link: https://doctor.vaccinationcentre.com";
                try
                {
                    var senderForDoctor = EmailSenderResolver.Resolve(doctor, _db);
                    UserEmail.SendEmail(doctor.Email, body, sender: senderForDoctor);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Error sending email: " + ex.Message);

                    // Return a 500 status code
                    return StatusCode(500, ex.Message);
                }
            }
            return Ok();
        }

        [HttpPost]
        public Response<DoctorDTO> Post(DoctorDTO doctorDTO)
        {
            if (string.IsNullOrWhiteSpace(doctorDTO.DisplayName)
                || string.IsNullOrWhiteSpace(doctorDTO.Email)
                || string.IsNullOrWhiteSpace(doctorDTO.MobileNumber)
                || string.IsNullOrWhiteSpace(doctorDTO.CountryCode)
                || string.IsNullOrWhiteSpace(doctorDTO.Password))
            {
                return new Response<DoctorDTO>(false, "Name, email, mobile number and password are required.", null);
            }
            if (doctorDTO.Password.Length < 8)
                return new Response<DoctorDTO>(false, "Password must be at least 8 characters.", null);
            var phoneErr = PhoneRules.Check(doctorDTO.CountryCode, doctorDTO.MobileNumber, out var phoneNorm);
            if (phoneErr != null) return new Response<DoctorDTO>(false, phoneErr, null);
            doctorDTO.MobileNumber = phoneNorm;

            // Duplicate check on the sign-in number: login matches mobile + country + UserType, so a second
            // DOCTOR login on the same number must be refused. Doctors.PhoneNo is not checked: sign-up no
            // longer sends it (it arrives as ""), so comparing it matched any doctor with a blank PhoneNo
            // and refused every new sign-up. Patients see the clinic phone, not this number.
            var mobileTaken = _db.Users.Any(u => u.UserType == "DOCTOR"
                && u.CountryCode == doctorDTO.CountryCode
                && u.MobileNumber == doctorDTO.MobileNumber);
            var emailTaken = _db.Doctors.Any(d => d.Email == doctorDTO.Email);

            if (mobileTaken && emailTaken)
            {
                return new Response<DoctorDTO>(false, "Both phone number and email are already in use. Please try different ones.", null);
            }
            else if (mobileTaken)
            {
                return new Response<DoctorDTO>(false, "Phone number is already in use. Please try a different phone number.", null);
            }
            else if (emailTaken)
            {
                return new Response<DoctorDTO>(false, "Email already exists. Please try another email.", null);
            }

            TextInfo textInfo = new CultureInfo("en-US", false).TextInfo;

            if (!string.IsNullOrEmpty(doctorDTO.DisplayName))
                doctorDTO.FirstName = textInfo.ToTitleCase(doctorDTO.DisplayName);
            if (!string.IsNullOrEmpty(doctorDTO.DisplayName))
                doctorDTO.DisplayName = textInfo.ToTitleCase(doctorDTO.DisplayName);
            if (!string.IsNullOrEmpty(doctorDTO.Qualification))
                doctorDTO.Qualification = textInfo.ToTitleCase(doctorDTO.Qualification);
            
            {
                // 2- save User first
                User userDB = new User();
                userDB.MobileNumber = doctorDTO.MobileNumber;
                userDB.Password = doctorDTO.Password;
                userDB.CountryCode = doctorDTO.CountryCode;
                userDB.UserType = "DOCTOR";
                _db.Users.Add(userDB);
                _db.SaveChanges();
                // 2- save Doctor 
                Doctor doctorDB = _mapper.Map<Doctor>(doctorDTO);
                doctorDB.ValidUpto = DateTime.UtcNow.AddDays(30);
                doctorDB.ProfileImage = "";
                // doctorDB.SignatureImage = "";
                doctorDB.UserId = userDB.Id;
                // POST /api/doctor is anonymous: never trust privilege/billing fields from the body.
                // Owner's defaults (2026-12-26): Invoice, Follow up, Cold chain and Clinic booking on;
                // every other permission, own website/email, SMS quota and SMTP start off.
                doctorDB.Id = 0;
                doctorDB.User = userDB;       // never a User or Clinics sent in the body
                doctorDB.Clinics = new HashSet<Clinic>();
                doctorDB.AllowSupplier = false;
                doctorDB.AllowFinancial = false;
                doctorDB.AllowSalesReport = false;
                doctorDB.AllowAgent = false;
                doctorDB.AllowTravel = false;
                doctorDB.AllowAdult = false;
                doctorDB.AllowDevelopmentalAssessment = false;
                doctorDB.AllowHomeBooking = false;
                doctorDB.AllowClinicBooking = true;
                doctorDB.AllowAnalytics = false;
                doctorDB.AllowAssistant = false;
                doctorDB.AllowColdChain = true;
                doctorDB.AllowManager = false;
                doctorDB.AllowOwnWebsite = false;
                doctorDB.WebsiteUrl = null;
                doctorDB.AllowOwnEmail = false;
                doctorDB.SmtpHost = null;
                doctorDB.SmtpPort = null;
                doctorDB.SmtpUseSsl = false;
                doctorDB.SmtpUsername = null;
                doctorDB.SmtpPassword = null;
                doctorDB.SmtpFromEmail = null;
                doctorDB.SmtpFromName = null;
                doctorDB.SMSLimit = 0;
                doctorDB.InvoiceNumber = null;
                doctorDB.AllowInvoice = true;
                doctorDB.AllowFollowUp = true;
                doctorDB.AllowChart = false; // no chart feature yet
                doctorDB.AllowInventory = false;
                _db.Doctors.Add(doctorDB);
                _db.SaveChanges();
                doctorDTO.Id = doctorDB.Id;

                // Seed this doctor's schedule from the default template (DoctorId = 1),
                // same source DoctorScheduleController.GetSingle falls back to on first read.
                var defaultDoctorSchedules = _db.DoctorSchedules.Where(ds => ds.DoctorId == 1).ToList();
                foreach (var defaultSchedule in defaultDoctorSchedules)
                {
                    _db.DoctorSchedules.Add(new DoctorSchedule
                    {
                        DoctorId = doctorDB.Id,
                        DoseId = defaultSchedule.DoseId,
                        GapInDays = defaultSchedule.GapInDays,
                        IsActive = defaultSchedule.IsActive
                    });
                }
                _db.SaveChanges();

                // var vaccines = _db.Vaccines.Include(x => x.Brands).ToList();
                // bool brandamount = _db.BrandAmounts.Any(x => x.DoctorId == doctorDTO.Id);
                // if (brandamount == false)
                // {
                //     foreach (var vaccine in vaccines)
                //     {
                //         var brands = vaccine.Brands;
                //         foreach (var brand in brands)
                //         {
                //             BrandAmount ba = new BrandAmount();
                //             ba.SalePrice = 0;
                //             ba.DoctorId = doctorDB.Id;
                //             ba.Quantity = 0;
                //             ba.BrandId = brand.Id;
                //             _db.BrandAmounts.Add(ba);
                //             _db.SaveChanges();
                //         }
                //     }
                // }

                var body = "Hi " + doctorDTO.DisplayName + ",\n"
                    + "You are successfully registered in vaccinationcentre.com\n\n"
                    + "Your account credentials are:\n"
                    + "ID/Mobile Number: " + doctorDTO.MobileNumber + "\n"
                    + "Password: " + doctorDTO.Password + "\n"
                    + "Web Link: https://doctor.vaccinationcentre.com";
                // Brand-new doctor account: they can't have own SMTP settings configured yet,
                // so use the app-wide default sender.
                var senderForNewDoctor = EmailSenderResolver.Resolve(null, _db);
                UserEmail.SendEmail(doctorDTO.Email, body, sender: senderForNewDoctor);
            }
            doctorDTO.Password = ""; // never echo the password back
            return new Response<DoctorDTO>(true, null, doctorDTO);
        }

        [HttpPost("{id}/update-images")]
        public Response<DoctorDTO> UpdateUploadedImages(int id)
        {
            var dbDoctor = _db.Doctors.Where(d => d.Id == id).FirstOrDefault();
            if (dbDoctor == null)
            {
                return new Response<DoctorDTO>(false, "Doctor not found", null);
            }

            if (HttpContext.Request.Form.Files.Any())
            {
                var httpPostedProfileImage = HttpContext.Request.Form.Files["ProfileImage"];
                // var httpPostedSignatureImage = HttpContext.Request.Form.Files["SignatureImage"];
                if (httpPostedProfileImage != null)
                {
                    var fileSavePath = Path.Combine(_host.ContentRootPath, "Content/UserImages", httpPostedProfileImage.FileName);
                    using (var fileStream = new FileStream(fileSavePath, FileMode.Create))
                        httpPostedProfileImage.CopyToAsync(fileStream);
                    dbDoctor.ProfileImage = httpPostedProfileImage.FileName;
                }

                // if (httpPostedSignatureImage != null)
                // {
                //     var fileSavePath = Path.Combine(_host.ContentRootPath, "Content/UserImages", httpPostedSignatureImage.FileName);
                //     using (var fileStream = new FileStream(fileSavePath, FileMode.Create))
                //         httpPostedSignatureImage.CopyToAsync(fileStream);
                //     dbDoctor.SignatureImage = httpPostedSignatureImage.FileName;
                // }
                _db.SaveChanges();
                return new Response<DoctorDTO>(true, null, null);
            }

            return new Response<DoctorDTO>(false, "invalid files in request", null);
        }

        [Owns(OwnerKind.Doctor, "Id")]
        [HttpPut("{id}")]
        public Response<DoctorDTO> Put(int Id, DoctorDTO doctorDTO)
        {

            var dbDoctor = _db.Doctors.Where(c => c.Id == Id).FirstOrDefault();
            if (dbDoctor == null)
            {
                return new Response<DoctorDTO>(false, "Doctor not found", null);
            }
            dbDoctor.FirstName = doctorDTO.FirstName;
            dbDoctor.DisplayName = doctorDTO.DisplayName;
            dbDoctor.Email = doctorDTO.Email;
            dbDoctor.PMDC = doctorDTO.PMDC;
            dbDoctor.PhoneNo = doctorDTO.PhoneNo;
            dbDoctor.ShowPhone = doctorDTO.ShowPhone;
            dbDoctor.ShowMobile = doctorDTO.ShowMobile;
            dbDoctor.Qualification = doctorDTO.Qualification;
            dbDoctor.AdditionalInfo = doctorDTO.AdditionalInfo;
            dbDoctor.ProfileImage = doctorDTO.ProfileImage;
            // dbDoctor.SignatureImage = doctorDTO.SignatureImage;

            //dbDoctor = Mapper.Map<DoctorDTO, Doctor>(doctorDTO, dbDoctor);
            //entities.Entry<Doctor>(dbDoctor).State = System.Data.Entity.EntityState.Modified;
            _db.SaveChanges();
            return new Response<DoctorDTO>(true, null, doctorDTO);

        }

        [AdminOnly]
        [HttpPut("{id}/update-permission")]
        public Response<DoctorDTO> UpdatePermissions(int Id, DoctorDTO doctorDTO)
        {
            var dbDoctor = _db.Doctors.Where(c => c.Id == Id).FirstOrDefault();
            if (dbDoctor == null)
            {
                return new Response<DoctorDTO>(false, "Doctor not found", null);
            }

            dbDoctor.AllowInvoice = doctorDTO.AllowInvoice;
            dbDoctor.AllowFollowUp = doctorDTO.AllowFollowUp;
            dbDoctor.AllowChart = doctorDTO.AllowChart;
            dbDoctor.AllowInventory = doctorDTO.AllowInventory;
            dbDoctor.AllowSupplier  = doctorDTO.AllowInventory;
            dbDoctor.AllowFinancial = doctorDTO.AllowFinancial;
            dbDoctor.AllowSalesReport = doctorDTO.AllowSalesReport;
            dbDoctor.AllowAgent     = doctorDTO.AllowAgent;
            dbDoctor.AllowTravel    = doctorDTO.AllowTravel;
            dbDoctor.AllowAdult     = doctorDTO.AllowAdult;
            dbDoctor.AllowDevelopmentalAssessment = doctorDTO.AllowDevelopmentalAssessment;
            dbDoctor.AllowHomeBooking  = doctorDTO.AllowHomeBooking;
            dbDoctor.AllowClinicBooking = doctorDTO.AllowClinicBooking;
            dbDoctor.AllowAnalytics     = doctorDTO.AllowAnalytics;
            dbDoctor.AllowAssistant     = doctorDTO.AllowAssistant;
            dbDoctor.AllowColdChain     = doctorDTO.AllowColdChain;
            dbDoctor.AllowManager       = doctorDTO.AllowManager;
            dbDoctor.AllowOwnWebsite    = doctorDTO.AllowOwnWebsite;
            dbDoctor.AllowOwnEmail      = doctorDTO.AllowOwnEmail;
            _db.SaveChanges();
            //  dbDoctor = _mapper.Map<DoctorDTO, Doctor>(doctorDTO, dbDoctor);
            return new Response<DoctorDTO>(true, null, doctorDTO);
        }

        [AdminOnly]
        [HttpPut("{id}/validUpto")]
        public Response<DoctorDTO> ChangeValidity(int Id, DoctorDTO doctorDTO)
        {
            var dbDoctor = _db.Doctors.Where(x => x.Id == Id).FirstOrDefault();
            if (dbDoctor == null)
            {
                return new Response<DoctorDTO>(false, "Doctor not found", null);
            }
            dbDoctor.ValidUpto = doctorDTO.ValidUpto;
            _db.SaveChanges();

            DoctorDTO doctorDTOs = _mapper.Map<DoctorDTO>(dbDoctor);
            return new Response<DoctorDTO>(true, null, doctorDTOs);
        }

         [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
         [Owns(OwnerKind.Doctor, "id")]
         [HttpGet("{id}/{currentPage}/childs/")]
        public Response<IEnumerable<ChildDTO>> GetAllChildsOfaDoctor(int id, int currentPage, [FromQuery] string searchKeyword)
        {
            {
                var doctor = _db.Doctors.Include(x => x.Clinics).Where(c => c.Id == id).FirstOrDefault();
                if (doctor == null)
                    return new Response<IEnumerable<ChildDTO>>(false, "Doctor not found", null);
                else
                {
                    List<ChildDTO> childDTOs = new List<ChildDTO>();
                    // var doctorClinics = doctor.Clinics;
                    var doctorClinics = _db.Clinics.Include(x => x.Childs).Where(x => x.DoctorId == doctor.Id).ToList();

                   foreach (var clinic in doctorClinics)
                    {
                        // Load the clinic's children WITH their parent User so the phone-number
                        // clause below can read User.CountryCode/MobileNumber. (clinic.Childs
                        // from the Clinics query has no User loaded and must not be filtered on.)
                        var doctorChilds = _db
                            .Childs.Include(x => x.User)
                            .Where(x => x.ClinicId == clinic.Id)
                            .ToList();
                        if (!String.IsNullOrEmpty(searchKeyword))
                        {
                            var searchKeywordLower = searchKeyword.Trim().ToLower();
                            // Normalize a separate copy for phone-number matching; do not mutate searchKeyword itself
                            var normalizedPhoneKeyword = NormalizePhoneNumber(searchKeyword);
                            // Only match on phone when the keyword actually normalizes to digits.
                            // Otherwise NormalizePhoneNumber("") -> "" and Contains("") is true for
                            // EVERY child, turning a name search into a match-all.
                            bool hasPhoneKeyword = !String.IsNullOrEmpty(normalizedPhoneKeyword);

                            childDTOs.AddRange(
                                _mapper.Map<List<ChildDTO>>(
                                    doctorChilds
                                        .Where(x =>
                                            (x.Name ?? "").Trim()
                                                .ToLower()
                                                .Contains(searchKeywordLower)
                                            || (x.FatherName ?? "").Trim()
                                                .ToLower()
                                                .Contains(searchKeywordLower)
                                            || (x.Email ?? "").Trim().ToLower().Contains(searchKeywordLower)
                                            || (hasPhoneKeyword
                                                && x.User != null
                                                && NormalizePhoneNumber(
                                                        x.User.CountryCode + x.User.MobileNumber
                                                    )
                                                    .Contains(normalizedPhoneKeyword)) // Normalize phone number
                                        )
                                        .ToList<Child>()
                                )
                            );
                        }
                        else
                        {
                            childDTOs.AddRange(
                                _mapper.Map<List<ChildDTO>>(doctorChilds.ToList<Child>())
                            );
                        }
                    }
                    var clinicNames = doctorClinics.ToDictionary(c => c.Id, c => c.Name);
                    foreach (var item in childDTOs)
                    {
                        item.ClinicName = clinicNames.TryGetValue(item.ClinicId, out var cn) ? cn : "";
                        var dbChild = _db.Childs.Where(x => x.Id == item.Id).Include(x => x.User).FirstOrDefault();
                        if (dbChild?.User != null)
                        {
                            item.MobileNumber = dbChild.User.CountryCode + dbChild.User.MobileNumber;
                        }
                    }
                    return new Response<IEnumerable<ChildDTO>>(true, null, childDTOs.OrderByDescending(x => x.Id).ToList().Skip(15 * currentPage).Take(15));
                }
            }
        }

        private string NormalizePhoneNumber(string phoneNumber)
        {
            if (string.IsNullOrEmpty(phoneNumber))
                return string.Empty;

            // Strip all whitespace and dashes, not just leading/trailing
            phoneNumber = Regex.Replace(phoneNumber, @"[\s-]", "");

            if (phoneNumber.StartsWith("+"))
                phoneNumber = phoneNumber.Substring(1);
            if (phoneNumber.StartsWith("00"))
                phoneNumber = phoneNumber.Substring(2);
            if (phoneNumber.StartsWith("0"))
                phoneNumber = phoneNumber.Substring(1);

            return phoneNumber;
        }

        [AdminOnly]
        [HttpDelete("{id}")]
        public Response<string> Delete(int Id)
        {
            {
                var stockBlock = VaccineAPI.Services.InventoryDeleteGuard.ForDoctor(_db, Id);
                if (stockBlock != null)
                    return new Response<string>(false, stockBlock, null);
                var dbDoctor = _db.Doctors.Include(x => x.User).Include(x => x.DoctorSchedules).Include(x => x.FollowUps)
                    .Include(x => x.Clinics).ThenInclude(x => x.Childs).Where(c => c.Id == Id).FirstOrDefault();
                if (dbDoctor == null)
                {
                    return new Response<string>(false, "Doctor not found", null);
                }
                foreach (var clinic in dbDoctor.Clinics)
                {
                    foreach (var child in clinic.Childs)
                    {
                        var dbChild = _db.Childs.Where(x => x.Id == child.Id).Include(x => x.Schedules).Include(x => x.User).ThenInclude(x => x.Childs).Include(x => x.FollowUps).FirstOrDefault();
                        if (dbChild == null)
                        {
                            continue;
                        }
                        _db.Schedules.RemoveRange(dbChild.Schedules);
                        _db.FollowUps.RemoveRange(dbChild.FollowUps);
                        if (dbChild.User != null && dbChild.User.Childs.Count == 1)
                            _db.Users.Remove(dbChild.User);
                        _db.Childs.Remove(dbChild);
                    }
                }
                _db.DoctorSchedules.RemoveRange(dbDoctor.DoctorSchedules);
                _db.Clinics.RemoveRange(dbDoctor.Clinics);
                if (dbDoctor.User != null)
                {
                    _db.Users.Remove(dbDoctor.User);
                }
                _db.Doctors.Remove(dbDoctor);
                _db.SaveChanges();
                return new Response<string>(true, "Doctor is deleted successfully", null);
            }
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Doctor, "id")]
        [HttpGet("{id}/appointments")]
        public async Task<ActionResult<string>> GetDoctorAppointmentsWithinDateRange(long id, DateTime fromDate, DateTime toDate)
        {
            // Query the database to find the clinics associated with the provided doctor ID
            var clinics = await _db.Clinics.Where(c => c.DoctorId == id).ToListAsync();

            // Print the provided parameters and clinic data
            string result = $"Doctor ID: {id}, From Date: {fromDate}, To Date: {toDate}\n";
            foreach (var clinic in clinics)
            {
                result += $"Clinic ID: {clinic.Id}, Clinic Name: {clinic.Name}\n";
            }

            // Return the result
            return result;
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Doctor, "id")]
        [Owns(OwnerKind.Child, "childId")]
        [HttpGet("{id}/children/{childId}/schedules")]
        public async Task<ActionResult<IEnumerable<Schedule>>> GetSchedulesForChild(long id, long childId, DateTime fromDate, DateTime toDate)
        {
            try
            {
                // Query the database to find the schedules for the specified child ID within the provided date range
                var schedules = await _db.Schedules
                    .Where(s => s.ChildId == childId && s.Date >= fromDate && s.Date <= toDate)
                    .ToListAsync();

                if (schedules == null || !schedules.Any())
                {
                    return NotFound($"No schedules found for child ID {childId} within the provided date range");
                }

                return Ok(schedules);
            }
            catch (Exception ex)
            {
                return StatusCode(500, $"An error occurred while retrieving schedules for child ID {childId}: {ex.Message}");
            }
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Child, "childId")]
        [HttpPatch]
        [Route("/update_date_for_Vacations")]
        public async Task<IActionResult> UpdateSchedulesForChild(long childId, [FromQuery] string fromDate, [FromQuery] string toDate)
        {
            try
            {
                var parsedFromDate = DateTime.Parse(fromDate);
                var parsedToDate = DateTime.Parse(toDate);

                // Fetch schedules for the specified child ID
                var schedules = await _db.Schedules
                    .Where(s => s.ChildId == childId && s.Date >= parsedFromDate && s.Date <= parsedToDate)
                    .ToListAsync();

                if (schedules == null || !schedules.Any())
                {
                    return NotFound($"No schedules found for child ID {childId} to update");
                }

                // Update the dates in the fetched schedules
                var updatedDate = parsedToDate.AddDays(1);
                foreach (var schedule in schedules)
                {
                    schedule.Date = updatedDate;
                }

                // Save changes to the database
                await _db.SaveChangesAsync();

                return Ok("Schedules updated successfully");
            }
            catch (Exception ex)
            {
                return StatusCode(500, $"An error occurred while updating schedules for child ID {childId}: {ex.Message}");
            }
        }
        // VacAdmin's doctor list. Was public and carried every doctor's password.
        [AdminOnly]
        [HttpGet("allDoc")]
        public async Task<Response<List<DoctorDTO>>> GetDoc()
        {

            var dbdoctor = await _db.Doctors.Include(x => x.User).Include(x => x.Clinics)
                .Where(x => !x.User.MobileNumber.StartsWith(VaccineAPI.Services.DoctorEraser.ErasedMobilePrefix)).ToListAsync();
            List<DoctorDTO> doctorDTO = _mapper.Map<List<DoctorDTO>>(dbdoctor);
            foreach (var d in doctorDTO)
                if (d.User != null) { d.User.Password = ""; d.User.SecurityStamp = ""; }

            if (dbdoctor == null)
                return new Response<List<DoctorDTO>>(false, "Not Found", null);

            return new Response<List<DoctorDTO>>(true, null, doctorDTO);
        }

        [Owns(OwnerKind.Child, "childId")]
        [HttpPatch("update-clinic-id")]
        public async Task<ActionResult<Response<string>>> UpdateClinicIdForChild(
            [FromQuery] int? doctorId,
            [FromQuery] long childId,
            [FromQuery] long? clinicId
        )
        {
            try
            {

                var child = await _db.Childs.FindAsync(childId);
                if (child == null)
                    return NotFound(new Response<string>(false, $"Child with ID {childId} not found", null));

                Clinic clinic;
                if (clinicId.HasValue && clinicId.Value > 0)
                {
                    clinic = await _db.Clinics.FirstOrDefaultAsync(x => x.Id == clinicId.Value);
                    if (clinic == null)
                        return NotFound(new Response<string>(false, $"Clinic with ID {clinicId.Value} not found", null));
                }
                else
                {
                    if (!doctorId.HasValue || doctorId.Value <= 0)
                        return BadRequest(new Response<string>(false, "Either clinicId or doctorId is required", null));

                    clinic = await _db.Clinics.FirstOrDefaultAsync(x => x.DoctorId == doctorId.Value);
                    if (clinic == null)
                        return NotFound(new Response<string>(false, $"Clinic with Doctor ID {doctorId.Value} not found", null));
                }

                // Staff may only point a patient at one of their own doctor's clinics. Agents and
                // parents (referral / self-registration) legitimately pick another doctor.
                var caller = AuthContext.Current;
                if (caller != null && (caller.Role == "DOCTOR" || caller.Role == "PA" || caller.Role == "MANAGER")
                    && !CallerGuard.OwnsClinic(_db, clinic.Id))
                    return StatusCode(403, new Response<string>(false, "You can only assign patients to your own clinics", null));

                child.ClinicId = clinic.Id;

                await _db.SaveChangesAsync();

                return Ok(new Response<string>(true, null, "Clinic ID updated successfully"));
            }
            catch (DbUpdateException dbEx)
            {
                return StatusCode(500, new Response<string>(
                    false,
                    $"An error occurred while updating clinic ID for child ID {childId}: {dbEx.InnerException?.Message}",
                    null
                ));
            }
            catch (Exception ex)
            {
                return StatusCode(500, new Response<string>(
                    false,
                    $"An error occurred while updating clinic ID for child ID {childId}: {ex.Message}",
                    null
                ));
            }
        }

        [HttpGet("with-clinics")]
        public async Task<Response<List<DoctorDTO>>> GetDoctorsWithClinics()
        {
            try
            {
                var doctors = await _db.Doctors
                    .Include(x => x.Clinics)
                    .Where(x => x.Clinics.Any())  // Only get doctors that have clinics
                    .Where(x => !x.User.MobileNumber.StartsWith(VaccineAPI.Services.DoctorEraser.ErasedMobilePrefix))
                    .OrderBy(x => x.Id)
                    .ToListAsync();

                if (doctors == null || !doctors.Any())
                {
                    return new Response<List<DoctorDTO>>(false, "No doctors found with clinics", null);
                }

                List<DoctorDTO> doctorDTOs = _mapper.Map<List<DoctorDTO>>(doctors);
                return new Response<List<DoctorDTO>>(true, null, doctorDTOs);
            }
            catch (Exception ex)
            {
                return new Response<List<DoctorDTO>>(false, $"An error occurred while fetching doctors: {ex.Message}", null);
            }
        }
    }
}