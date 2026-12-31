using VaccineAPI.Services;
﻿using System.Globalization;
using System.Net.Mail;
using System.Text;
using AutoMapper;
using CsvHelper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using VaccineAPI.ModelDTO;
using VaccineAPI.Models;
using iTextSharp.text;
using iTextSharp.text.pdf;
using QRCoder;
using iTextSharpImage = iTextSharp.text.Image;
using iTextSharpFont = iTextSharp.text.Font;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Configuration;

// using WebApi.Out3Cache.V2;
namespace VaccineAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class ChildController : ControllerBase
    {
        private readonly Context _db;
        private readonly IMapper _mapper;
        private readonly IWebHostEnvironment _host;
        private readonly IConfiguration _config;
        public ChildController(Context context, IMapper mapper, IWebHostEnvironment host, IConfiguration config)
        {
            _db = context;
            _mapper = mapper;
            _host = host;
            _config = config;
        }

        // Secret used to sign parent magic-link tokens. Mirrors ScheduleController/UserController.
        private string LinkLoginSecret() => SigningKeys.Link(_config);

        [Owns(OwnerKind.Child, "id")]
        [HttpPut("{id:long}/toggle-active")]
        public ActionResult<Response<ChildDTO>> ToggleActiveStatus(long id)
        {
            try
            {
                var child = _db.Childs
                    .FirstOrDefault(c => c.Id == id);
                if (child == null)
                {
                    return NotFound(new Response<ChildDTO>(false, $"Child not found with ID: {id}", null));
                }

                // Toggle the IsInactive status
                child.IsInactive = !child.IsInactive;

                // Track changes explicitly
                _db.Entry(child).State = EntityState.Modified;

                // Save changes and capture the number of affected rows
                var affectedRows = _db.SaveChanges();

                if (affectedRows > 0)
                {
                    var childDTO = _mapper.Map<ChildDTO>(child);
                    return Ok(new Response<ChildDTO>(true, $"Active status updated successfully for child ID: {id}", childDTO));
                }
                else
                {
                    return StatusCode(500, new Response<ChildDTO>(false, $"Failed to update child with ID: {id}", null));
                }
            }
            catch (Exception ex)
            {
                // Log the full exception details
                Console.WriteLine($"Error in ToggleActiveStatus: {ex}");
                return StatusCode(500, new Response<ChildDTO>(false, $"An error occurred: {ex.Message}", null));
            }
        }

       [Owns(OwnerKind.Child, "childId")]
       [HttpGet("invoice-id")]
       public ActionResult<Response<InvoiceDTO>> GetInvoiceId([FromQuery] long doseId, [FromQuery] long childId)
       {
           var invoice = _db.Invoices.FirstOrDefault(i => i.DoseId == doseId && i.ChildId == childId);
           if (invoice != null)
           {
               var invoiceDto = new InvoiceDTO
               {
                   InvoiceId = invoice.InvoiceId,
                   Amount = invoice.Amount,
               };
               return Ok(new Response<InvoiceDTO>(true, $"Invoice found against given Child Id & Dose Id: {doseId} & {childId}", invoiceDto));
           }
           else
           {
               return NotFound(new Response<InvoiceDTO>(false, "Invoice not found for the given DoseId and ChildId.", null));
           }
       }

       [Owns(OwnerKind.Child, "childId")]
       [HttpGet("schedule-amount")]
        public ActionResult<Response<decimal>> GetScheduleAmount(long Id, long doseId, long childId, long? clinicId = null)
        {
            var schedule = _db.Schedules
                .FirstOrDefault(s => s.DoseId == doseId && s.ChildId == childId && s.Id == Id);

            if (schedule == null)
                return Ok(new Response<decimal>(false, "Schedule not found.", 0));

            // Amount is set — return it (normal first-download case)
            if (schedule.Amount != null)
                return Ok(new Response<decimal>(true, "Amount found.", schedule.Amount.Value));

            // Amount was cleared by ungive — look up fresh brand price for the actor's current clinic
            if (schedule.BrandId != null && clinicId.HasValue && clinicId.Value > 0)
            {
                var clinic = _db.Clinics.FirstOrDefault(c => c.Id == clinicId.Value);
                if (clinic != null)
                {
                    var brandAmt = _db.BrandAmounts
                        .FirstOrDefault(x => x.BrandId == schedule.BrandId
                                          && x.DoctorId == clinic.DoctorId
                                          && x.ClinicId == clinicId.Value);
                    if (brandAmt != null)
                        return Ok(new Response<decimal>(true, "Brand price found.", brandAmt.SalePrice));
                }
            }

            // OHF, no brand, or no clinic context — return 0, user enters manually
            return Ok(new Response<decimal>(false, "Amount not found.", 0));
        }

       [Owns(OwnerKind.Child, "childId")]
       [HttpGet("invoice-total")]
        public ActionResult<Response<decimal>> GetInvoiceTotal([FromQuery] long childId, [FromQuery] string scheduleDate)
        {
            if (!DateTime.TryParse(scheduleDate, out var date))
                return Ok(new Response<decimal>(false, "Invalid date.", 0));

            var submission = _db.InvoiceSubmissions
                .Where(x => x.ChildId == childId
                         && x.InvoiceDate.Date == date.Date
                         && x.InvoiceStatus != "Cancelled"
                         && x.InvoiceStatus != "UngiveReversal")
                .OrderByDescending(x => x.Id)
                .FirstOrDefault();

            if (submission == null)
                return Ok(new Response<decimal>(false, "No invoice found for this visit.", 0));

            return Ok(new Response<decimal>(true, "Total found.", submission.TotalAmount));
        }

        // Direct-by-ID counterpart to GetInvoiceTotal above — used once a dose carries
        // Schedule.InvoiceSubmissionId, so lookup is a primary-key read instead of a date
        // match. Still excludes Cancelled/UngiveReversal so a voided invoice doesn't show
        // as a live total.
        [HttpGet("invoice-total-by-id")]
        public ActionResult<Response<decimal>> GetInvoiceTotalById([FromQuery] long invoiceSubmissionId)
        {
            var submission = _db.InvoiceSubmissions
                .Where(x => x.Id == invoiceSubmissionId
                         && x.InvoiceStatus != "Cancelled"
                         && x.InvoiceStatus != "UngiveReversal")
                .FirstOrDefault();

            if (submission == null)
                return Ok(new Response<decimal>(false, "No active invoice found.", 0));

            return Ok(new Response<decimal>(true, "Total found.", submission.TotalAmount));
        }

       [HttpGet("consultation-fee/{invoiceId}")]
        public ActionResult<decimal> GetConsultationFeeByInvoiceId(string invoiceId)
        {
            var fee = _db.Fee.FirstOrDefault(f => f.InvoiceId == invoiceId);
            if (fee != null)
            {
                var FeeDto = new FeeDTO
                    {
                        InvoiceId = fee.InvoiceId,
                        Amount = fee.Amount,
                    };
                return Ok(new Response<FeeDTO>(true, $"Fee found for invoice id: {invoiceId}", FeeDto));
            }
            else
            {
                return NotFound("Consultation fee not found for the given invoice id.");
            }
        }

        // Same ChildId+date scoping as GetInvoiceTotal above — reads the actual
        // consultation fee saved on THIS visit's InvoiceSubmission row, instead of
        // GetConsultationFeeByInvoiceId's legacy Fee-table lookup, which is keyed by
        // an InvoiceId that GetInvoiceId can resolve to any past visit for this
        // ChildId+DoseId (no date filter), silently resurfacing an old visit's fee.
        [Owns(OwnerKind.Child, "childId")]
        [HttpGet("consultation-fee-for-visit")]
        public ActionResult<Response<decimal>> GetConsultationFeeForVisit([FromQuery] long childId, [FromQuery] string scheduleDate, [FromQuery] long? invoiceSubmissionId = null)
        {
            if (!DateTime.TryParse(scheduleDate, out var date))
                return Ok(new Response<decimal>(false, "Invalid date.", 0));

            // Two visits given on one day have two invoices: with the visit's own invoice id the other one cannot answer.
            var submission = _db.InvoiceSubmissions
                .Where(x => x.ChildId == childId
                         && (invoiceSubmissionId > 0 ? x.Id == invoiceSubmissionId : x.InvoiceDate.Date == date.Date)
                         && x.InvoiceStatus != "Cancelled"
                         && x.InvoiceStatus != "UngiveReversal")
                .OrderByDescending(x => x.Id)
                .FirstOrDefault();

            if (submission == null)
                return Ok(new Response<decimal>(false, "No invoice found for this visit.", 0));

            return Ok(new Response<decimal>(true, "Fee found.", submission.ConsultationFee));
        }

        [HttpGet("/forgetemail/{email}")]
        public ActionResult ForgetChildDetailsByEmail(string email)
        {
            try
            {
                if (string.IsNullOrEmpty(email))
                {
                    return BadRequest("Email cannot be null or empty");
                }

                var child = _db.Childs.FirstOrDefault(c => c.Email == email);
                if (child == null)
                {
                    return NotFound("Child not found");
                }


                var userDetails = _db.Users.FirstOrDefault(u => u.Id == child.UserId);
                if (userDetails != null)
                {
                    var body = "Hi " + child.Name + " " + child.FatherName + ",\n" +
                        "Welcome to vaccinationcentre.com\n\n" +
                        "Your account credentials are:\n" +
                        "ID/Mobile Number: " + userDetails.MobileNumber + "\n" +
                        "Password: " + userDetails.Password + "\n" +
                        "Web Link: https://doctor.vaccinationcentre.com/";
                    try
                    {
                        var doctorForChild = _db.Clinics.Where(c => c.Id == child.ClinicId).Select(c => c.Doctor).FirstOrDefault();
                        var senderForChild = EmailSenderResolver.Resolve(doctorForChild, _db);
                        UserEmail.SendEmail(child.Email, body, sender: senderForChild);
                        return Ok("Email sent successfully");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("Error sending email: " + ex.Message);
                        return StatusCode(500, "Error sending email: " + ex.Message);
                    }
                }
                else
                {
                    return StatusCode(500, "User details not found for the child");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error: " + ex.Message);
                return StatusCode(500, "Internal server error: " + ex.Message);
            }
        }


        [RolesOnly("SUPERADMIN")]
        [HttpGet]
        public Response<IEnumerable<ChildDTO>> Get()
        {
            var dbChilds = _db.Childs.Include(x => x.User).ToList();
            List<ChildDTO> childDTOs = new List<ChildDTO>();
            foreach (var child in dbChilds)
            {
                ChildDTO childDTO = _mapper.Map<ChildDTO>(child);
                childDTO.CountryCode = child.User.CountryCode;
                childDTO.MobileNumber = child.User.MobileNumber;
                childDTOs.Add(childDTO);
            }

            return new Response<IEnumerable<ChildDTO>>(true, null, childDTOs);
        }

        [Owns(OwnerKind.Clinic, "id")]
        [HttpGet("clinic/{id}/{page}")]
        public Response<IEnumerable<ChildDTO>> GetChildByClinic(long id, int page)
        {
            var dbChilds = _db.Childs.Include(x => x.User)
                               .Where(x => x.ClinicId == id)
                               .OrderByDescending(x => x.Id)
                               .Skip(10 * page)
                               .Take(10)
                               .ToList();
            var clinicName = _db.Clinics.Where(c => c.Id == id).Select(c => c.Name).FirstOrDefault() ?? "";
            List<ChildDTO> childDTOs = new List<ChildDTO>();
            foreach (var child in dbChilds)
            {
                ChildDTO childDTO = _mapper.Map<ChildDTO>(child);
                childDTO.CountryCode = child.User.CountryCode;
                childDTO.MobileNumber = child.User.MobileNumber;
                childDTO.ClinicName = clinicName;
                childDTOs.Add(childDTO);
            }

            return new Response<IEnumerable<ChildDTO>>(true, null, childDTOs);
        }


        [Owns(OwnerKind.UserSelf, "id")]
        [HttpGet("user/{id}")]
        public Response<IEnumerable<ChildDTO>> GetChildByUser(long id)
        {
            var dbChilds = _db.Childs.Include(x => x.User).Where(x => x.UserId == id).OrderByDescending(x => x.Id).ToList();
            // The Vaccine.pk parent app shows only Doctor 1's children and refuses accounts with none (APP_BRAND_RULES R4).
            var clinicIds = dbChilds.Select(c => c.ClinicId).Distinct().ToList();
            var doctor1Clinics = _db.Clinics.Where(c => clinicIds.Contains(c.Id) && c.DoctorId == 1).Select(c => c.Id).ToHashSet();
            List<ChildDTO> childDTOs = new List<ChildDTO>();
            foreach (var child in dbChilds)
            {
                ChildDTO childDTO = _mapper.Map<ChildDTO>(child);
                childDTO.CountryCode = child.User.CountryCode;
                childDTO.MobileNumber = child.User.MobileNumber;
                childDTO.IsHomeBookingDoctor = doctor1Clinics.Contains(child.ClinicId);
                childDTOs.Add(childDTO);
            }

            return new Response<IEnumerable<ChildDTO>>(true, null, childDTOs);
        }

        [Owns(OwnerKind.Child, "Id")]
        [HttpGet("{Id}")]
        public Response<ChildDTO> GetSingle(int Id)
        {
            var dbChild = _db.Childs.Include(c => c.User).Where(c => c.Id == Id).FirstOrDefault();
            if (dbChild == null)
            {
                return new Response<ChildDTO>(false, "Child not found", null);
            }
            ChildDTO childDTO = _mapper.Map<ChildDTO>(dbChild);
            childDTO.CountryCode = dbChild.User.CountryCode;
            childDTO.MobileNumber = dbChild.User.MobileNumber;
            return new Response<ChildDTO>(true, null, childDTO);
        }

       [Owns(OwnerKind.Child, "id")]
       [HttpGet("{id}/schedule")]
       public async Task<Response<IEnumerable<ScheduleDTO>>> GetChildSchedule(int id)
       {
           try
           {
               var child = await _db.Childs
                   .AsNoTracking()
                   .Include(c => c.User)
                   .Include(c => c.Clinic)
                   .Include(c => c.Schedules)
                       .ThenInclude(s => s.Dose)
                   .Include(c => c.Schedules)
                       .ThenInclude(s => s.Brand)
                   .FirstOrDefaultAsync(c => c.Id == id);

           if (child == null)
           {
               return new Response<IEnumerable<ScheduleDTO>>(false, "Child not found", null);
           }
           var isHomeBookingDoctor = child.Clinic != null && child.Clinic.DoctorId == 1;
           var schedulesDTO = _mapper.Map<List<ScheduleDTO>>(child.Schedules.OrderBy(x => x.Date).ToList());
           foreach (var s in schedulesDTO)
           {
               if (s.Child != null) { s.Child.IsHomeBookingDoctor = isHomeBookingDoctor; s.Child.ClinicPhone = isHomeBookingDoctor ? child.Clinic?.PhoneNumber : null; }
           }
           return new Response<IEnumerable<ScheduleDTO>>(true, null, schedulesDTO);
           }
           catch (Exception ex)
           {
           return new Response<IEnumerable<ScheduleDTO>>( false, $"An error occurred: {ex.Message}", null);
           }
       }

        [Owns(OwnerKind.Child, "id")]
        [HttpGet("{id}/downloadcsv")]
        public IActionResult MyExportAction(int id)
        {
            var schedule =
                _db.Schedules.Where(x => x.ChildId == id).Include(x => x.Dose).ThenInclude(x => x.Vaccine).ToList();
            DateTime nextvisitDate = getNextDate(schedule);
            var progresses =
                _db.Childs.Include(x => x.User)
                    .Where(x => x.Id == id)
                    .ToList()
                    .Select(progress => new ChildCsvDTO()
                    {
                        Name = progress.Name,
                        FatherName = progress.FatherName,
                        DOB = progress.DOB.ToShortDateString(),
                        City = progress.City,
                        Next_Due_Date = nextvisitDate.ToString("yyyy/MM/dd"),
                        Next_Due_Vaccines = getNextVaccine(schedule, nextvisitDate),
                        Phone = progress.User.MobileNumber,
                        Email = progress.Email
                    });
            var stream = new MemoryStream();
            using (var writeFile = new StreamWriter(stream, Encoding.UTF8, 512, true))
            {
                var csv = new CsvWriter(writeFile, CultureInfo.InvariantCulture);
                csv.WriteRecords(progresses);
                csv.WriteRecords(progresses);
            }
            stream.Position = 0;  // reset stream
            return File(stream, "application/octet-stream", "Reports.csv");
        }


        [Owns(OwnerKind.Child, "arr")]
        [HttpGet("downloadcsv")]
        public IActionResult MyExportAction2([FromQuery(Name = "arr[]")] long[] arr)
        {
            List<Child> alerts = new List<Child>();
            var stream = new MemoryStream();
            using (var writeFile = new StreamWriter(stream, Encoding.UTF8, 512, true))
            {
                var csv = new CsvWriter(writeFile, CultureInfo.InvariantCulture);
                foreach (long id in arr)
                {
                    var schedule =
                        _db.Schedules.Where(x => x.ChildId == id).Include(x => x.Dose).ThenInclude(x => x.Vaccine).ToList();
                    DateTime nextvisitDate = getNextDate(schedule);
                    DateTime currentVisitDate = getDueDate(schedule);
                    var progresses = _db.Childs.Include(x => x.User)
                                         .Where(x => x.Id == id)
                                         .ToList()
                                         .Select(progress => new ChildCsvDTO()
                                         {
                                             Name = progress.Name,
                                             FatherName = progress.FatherName,
                                             DOB = progress.DOB.ToShortDateString(),
                                             City = progress.City,
                                             Due_Date = currentVisitDate.ToString("yyyy/MM/dd"),
                                             Due_Vaccines = getDueVaccine(schedule, currentVisitDate),
                                             Next_Due_Date = nextvisitDate.ToString("yyyy/MM/dd"),
                                             Next_Due_Vaccines = getNextVaccine(schedule, nextvisitDate),
                                             Phone = progress.User.MobileNumber,
                                             Email = progress.Email
                                         });
                    csv.WriteRecords(progresses);
                }
            }
            stream.Position = 0;  // reset stream
            return File(stream, "application/octet-stream", "Reports.csv");
        }

        private DateTime getDueDate(List<Schedule> schedul)
        {
            DateTime Now = Pkt.NowWall();
            foreach (var sch in schedul)
                if (sch.Date.Equals(Now)) return sch.Date;
            return Now;
        }

        private DateTime getNextDate(List<Schedule> schedul)
        {
            DateTime Now = Pkt.NowWall();
            foreach (var sch in schedul)
                if (sch.Date > Now) return sch.Date;
            return Now;
        }

        private string getDueVaccine(List<Schedule> schedu, DateTime dueDate)
        {
            string dueVaccines = "";
            foreach (var sch in schedu)
                if (sch.Date.Date.Equals(dueDate.Date))  // && sch.ChildId == 7970)
                    dueVaccines += (sch.Dose.Name + ",");
            return dueVaccines;
        }

        private string getNextVaccine(List<Schedule> schedu, DateTime nextDate)
        {
            string nextVaccines = "";
            foreach (var sch in schedu)
                if (sch.Date == nextDate)
                    nextVaccines += (sch.Dose.Name + ",");
            return nextVaccines;
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [HttpGet("{id}/GetChildAgainstMobile")]
        public Response<IEnumerable<ChildDTO>> GetChildAgainstMobile(string id)
        {
            User? user = _db.Users.Where(x => x.MobileNumber == id).FirstOrDefault();
            if (user != null)
            {
                var children = _db.Childs.Where(c => c.UserId == user.Id).ToList();
                IEnumerable<ChildDTO> childDTOs = _mapper.Map<IEnumerable<ChildDTO>>(children);
                return new Response<IEnumerable<ChildDTO>>(true, null, childDTOs);
            }
            else
            {
                return new Response<IEnumerable<ChildDTO>>(false, "Childs not found", null);
            }
        }

        [Owns(OwnerKind.Clinic, "id")]
        [HttpGet("{id}/GetCustomScheduleAgainsClinic")]
        public Response<DoctorScheduleDTO> GetCustomScheduleAgainsClinic(int id)
        {
            var clinic = _db.Clinics.Where(c => c.Id == id).FirstOrDefault();
            if (clinic?.Doctor == null)
            {
                return new Response<DoctorScheduleDTO>(false, "Clinic or doctor not found", null);
            }
            var doctorSchedule = clinic.Doctor.DoctorSchedules.FirstOrDefault();
            if (doctorSchedule != null)
            {
                DoctorScheduleDTO doctorScheduleDTO = _mapper.Map<DoctorScheduleDTO>(doctorSchedule);
                return new Response<DoctorScheduleDTO>(true, null, doctorScheduleDTO);
            }
            else
            {
                return new Response<DoctorScheduleDTO>(false, "Custom schedule is not added", null);
            }
        }

        [HttpGet("{id}/ScheduleVerify")]
        public IActionResult DownloadSchedulePDF(int id)
        {
            Child? dbScheduleChild;
            { dbScheduleChild = _db.Childs.Where(x => x.Id == id).FirstOrDefault(); }
            if (dbScheduleChild == null)
            {
                return NotFound("Child not found");
            }
            var stream = CreateSchedulePdf(id);
            var FileName = FileNamePart(dbScheduleChild.Name) + "_Schedule_" +
                           Pkt.NowWall().ToString("MMMM-dd-yyyy") + ".pdf";
            return File(stream, "application/pdf", FileName);
        }

        [HttpGet("{id}/verification-Schedule-PDF")]
        public IActionResult ViewSchedulePDF(int id)
        {
            Child? dbScheduleChild;
            { dbScheduleChild = _db.Childs.Where(x => x.Id == id).FirstOrDefault(); }
            if (dbScheduleChild == null)
            {
                return NotFound("Child not found");
            }
            var stream = CreateSchedulePdf(id);
            var FileName = FileNamePart(dbScheduleChild.Name) + "_Schedule_" +
                           Pkt.NowWall().ToString("MMMM-dd-yyyy") + ".pdf";
            Response.Headers.Add("X-Frame-Options", "ALLOWALL");
            Response.Headers.Add("Content-Disposition", $"inline; filename={FileName}");
            return File(stream, "application/pdf");
        }

        // Disease rows print the year the child had the disease, which the doctor enters as
        // DiseaseYear. The schedule Date is only the template due date of the dose that the
        // disease replaced, so printing its year was wrong (e.g. 2024 printed for a 2026 disease).
        // A fixed bulk-give bug once saved a full ISO datetime, so take the first 4 digits;
        // fall back to the schedule year only when no DiseaseYear was ever entered.
        private static string DiseaseYearLabel(Schedule s)
        {
            var raw = (s.DiseaseYear ?? "").Trim();
            if (System.Text.RegularExpressions.Regex.IsMatch(raw, @"^\d{4}")) return raw.Substring(0, 4);
            return s.Date.Date.ToString("yyyy");
        }

        private string GetYearOrMonthFromDaysSchedule(int days)
        {
        var ageMap = new Dictionary<int, string>
          {
        { 0, "At Birth" },
        { 1, "1 Day" },
        { 2, "2 Days" },
        { 3, "3 Days" },
        { 4, "4 Days" },
        { 5, "5 Days" },
        { 6, "6 Days" },
        { 7, "1 Week" },
        { 8, "8 Days" },
        { 9, "9 Days" },
        { 10, "10 Days" },
        { 11, "11 Days" },
        { 12, "12 Days" },
        { 13, "13 Days" },
        { 14, "2 Weeks" },
        { 15, "15 Days" },
        { 21, "3 Weeks" },
        { 28, "4 Weeks" },
        { 29, "29 Days" },
        { 35, "5 Weeks" },
        { 42, "6 Weeks" },
        { 49, "7 Weeks" },
        { 56, "8 Weeks" },
        { 63, "9 Weeks" },
        { 70, "10 Weeks" },
        { 77, "11 Weeks" },
        { 84, "12 Weeks" },
        { 91, "13 Weeks" },
        { 98, "14 Weeks" },
        { 105, "15 Weeks" },
        { 111, "15 Weeks + 6 Days" },
        { 112, "16 Weeks" },
        { 119, "17 Weeks" },
        { 126, "18 Weeks" },
        { 133, "19 Weeks" },
        { 140, "20 Weeks" },
        { 147, "21 Weeks" },
        { 154, "22 Weeks" },
        { 161, "23 Weeks" },
        { 168, "24 Weeks" },
        { 401, "1 Month" },
        { 402, "2 Months" },
        { 403, "3 Months" },
        { 404, "4 Months" },
        { 405, "5 Months" },
        { 406, "6 Months" },
        { 407, "7 Months" },
        { 408, "8 Months" },
        { 409, "9 Months" },
        { 410, "10 Months" },
        { 411, "11 Months" },
        { 412, "12 Months" },
        { 413, "13-15 Months" },
        { 414, "14 Months" },
        { 415, "13-15 Months" },
        { 416, "16 Months" },
        { 417, "17 Months" },
        { 418, "18-21 Months" },
        { 419, "18-21 Months" },
        { 420, "20 Months" },
        { 421, "21 Months" },
        { 422, "22 Months" },
        { 423, "23 Months" },
        { 424, "24 Months" },
        { 425, "25 Months" },
        { 426, "26 Months" },
        { 427, "27 Months" },
        { 428, "28 Months" },
        { 429, "29 Months" },
        { 430, "30 Months" },
        { 431, "31 Months" },
        { 432, "32 Months" },
        { 433, "33 Months" },
        { 434, "34 Months" },
        { 435, "35 Months" },
        { 436, "36 Months" },
        { 437, "37 Months" },
        { 438, "38 Months" },
        { 439, "39 Months" },
        { 440, "40 Months" },
        { 441, "41 Months" },
        { 442, "42 Months" },
        { 443, "43 Months" },
        { 444, "44 Months" },
        { 445, "45 Months" },
        { 446, "46 Months" },
        { 447, "47 Months" },
        { 448, "48 Months" },
        { 449, "49 Months" },
        { 450, "50 Months" },
        { 451, "51 Months" },
        { 452, "52 Months" },
        { 453, "53 Months" },
        { 454, "54 Months" },
        { 455, "55 Months" },
        { 456, "56 Months" },
        { 457, "57 Months" },
        { 458, "58 Months" },
        { 459, "59 Months" },
        { 460, "60 Months" },
        { 462, "62 Months" },
        { 4109, "109 Months" },
        { 4110, "110 Months" },
        { 4113, "113 Months" },
        { 4114, "114 Months" },
        { 4164, "164 Months" },
        { 3001, "1 Year" },
        { 3002, "2 Years" },
        { 3003, "3 Years" },
        { 3004, "4 Years" },
        { 3005, "5 Years" },
        { 3006, "6 Years" },
        { 3007, "7 Years" },
        { 3008, "8 Years" },
        { 3009, "9 Years" },
        { 3010, "10 Years" },
        { 3011, "11 Years" },
        { 3012, "12 Years" },
        { 3013, "13 Years" },
        { 3014, "14 Years" },
        { 3015, "15 Years" },
        { 3016, "16 Years" },
        { 3017, "17 Years" },
        { 3018, "18 Years" },
        { 3019, "19 Years" },
        { 3020, "20 Years" },
        { 30000, "Life Time" },
        { 212, "7 Months" }, { 243, "8 Months" }, { 274, "9 Months" },
        { 304, "10 Months" }, { 334, "11 Months" }, { 365, "1 Year" },
        { 395, "13-15 Months" }, { 486, "16 Months" }, { 517, "17 Months" },
        { 547, "18-21 Months" }, { 578, "18-21 Months" }, { 608, "20 Months" },
        { 639, "21 Months" }, { 669, "22 Months" }, { 699, "23 Months" },
        { 730, "2 Years" }, { 760, "25 Months" }, { 791, "26 Months" },
        { 821, "27 Months" }, { 851, "28 Months" }, { 882, "29 Months" },
        { 912, "30 Months" }, { 943, "31 Months" }, { 973, "32 Months" },
        { 1004, "33 Months" }, { 1034, "34 Months" }, { 1064, "35 Months" },
        { 1095, "3 Years" }, { 1460, "4 Years" }, { 1825, "5 Years" },
        { 2190, "6 Years" }, { 2555, "7 Years" }, { 2920, "8 Years" },
        { 3285, "9 Years" }, { 3650, "10 Years" }, { 4015, "11 Years" },
        { 4380, "12 Years" }, { 4745, "13 Years" }, { 5110, "14 Years" },
        { 5475, "15 Years" }, { 5840, "16 Years" }, { 6205, "17 Years" },
        { 6570, "18 Years" }, { 6935, "19 Years" }, { 7300, "20 Years" },
          };
          if (ageMap.ContainsKey(days))
              return ageMap[days];
          var closest = ageMap
              .Where(kvp => kvp.Key <= days)
              .OrderByDescending(kvp => kvp.Key)
              .FirstOrDefault();
          return closest.Value ?? $"{days} Days";
        }

        private int GetRowSpanCountForAge(string age, List<Schedule> schedules)
        {
            return schedules.Count(s => GetYearOrMonthFromDaysSchedule(s.Dose.MinAge) == age);
        }

        private Stream CreateSchedulePdf(int childId)
        {
            var dbChild = _db.Childs
                                  .Include(x => x.User)
                                  .Include(x => x.Clinic)
                                  .ThenInclude(x => x.Doctor)
                                  .Where(x => x.Id == childId)
                                  .FirstOrDefault();

            if (dbChild == null) 
            {
                return Stream.Null;
            }

            var dbDoctor = dbChild.Clinic?.Doctor;
            var child = _db.Childs
                                .Include(x => x.Schedules.Where(s => s.IsSkip != true)) // Exclude skipped schedules
                                .ThenInclude(x => x.Dose)
                                .Include(x => x.Schedules.Where(s => s.IsSkip != true))
                                .ThenInclude(x => x.Brand) 
                                .FirstOrDefault(c => c.Id == childId);

            var child1 = _db.Childs
                                .Include(x => x.Clinic)
                                .ThenInclude(x => x.Doctor)
                                .ThenInclude(d => d.DoctorSchedules)
                                .FirstOrDefault(c => c.Id == childId);                    
            if (child == null)
            {
                return Stream.Null;
            }

            var dbSchedules = child.Schedules
            .ToList();

            var Gender = 1;
            if (dbChild.Gender == "Girl") Gender = 2;
            int count = 0;

            var document = new Document(PageSize.A4, 45, 45, 30, 30);
            {
                var output = new MemoryStream();
                var writer = PdfWriter.GetInstance(document, output);
                writer.CloseStream = false;
                writer.PageEvent = new PDFFooter(child);
                document.Open();
                var baseUrl = "https://myapi.vaccinationcentre.com/api";
                var qrCodeUrl = VerifyQrUrl(dbDoctor, "vaccination", $"{baseUrl}/Child/{childId}/Download-Schedule-PDF");

                try
                {
                    using (QRCodeGenerator qrGenerator = new QRCodeGenerator())
                    using (QRCodeData qrCodeData = qrGenerator.CreateQrCode(qrCodeUrl, QRCodeGenerator.ECCLevel.Q))
                    {
                        var qrCode = new BitmapByteQRCode(qrCodeData);
                        byte[] qrCodeImage = qrCode.GetGraphic(18);
                        if (qrCodeImage != null && qrCodeImage.Length > 0)
                        {
                            using (MemoryStream ms = new MemoryStream(qrCodeImage))
                            {
                                var pdfQrCode = VectorQrImage(writer, qrCodeData, 60f);
                                pdfQrCode.ScaleAbsolute(60f, 60f);
                                float marginLeft = document.PageSize.Width / 2 - pdfQrCode.ScaledWidth / 2;
                                float qrCodeXPosition = marginLeft;
                                float marginTop = 0f - 4f;
                                float qrCodeYPosition = document.PageSize.Height - 100f - marginTop;
                                pdfQrCode.SetAbsolutePosition(qrCodeXPosition, qrCodeYPosition);
                                writer.DirectContent.AddImage(pdfQrCode);
                            }
                        }
                        else
                        {
                            Console.WriteLine($"Warning: QR code image for child ID {childId} was null or empty.");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error generating QR code: {ex.Message}");
                }
                PdfPTable upperTable = new PdfPTable(3);
                float[] upperTableWidths = new float[] { 230f, 75f, 230f };
                upperTable.HorizontalAlignment = 0;
                upperTable.TotalWidth = 510f;
                upperTable.LockedWidth = true;
                upperTable.SetWidths(upperTableWidths);
                upperTable.AddCell(CreateCell(dbDoctor?.DisplayName ?? "", "bold", 2, "left", "description"));

                var imgPath = dbChild.Clinic?.MonogramImage != null ? Path.Combine(_host.ContentRootPath, dbChild.Clinic.MonogramImage) : null;
                var logoPath = dbChild.Clinic?.MonogramImage != null ?
                    Path.Combine(_host.ContentRootPath, dbChild.Clinic.MonogramImage) : null;
                PdfPCell imageCell = new PdfPCell(new Phrase(""))
                {
                    Colspan = 1,
                    Rowspan = 2,
                    Border = 0,
                    FixedHeight = 50f,
                    HorizontalAlignment = Element.ALIGN_RIGHT
                };
                if (logoPath != null && System.IO.File.Exists(logoPath))
                {
                    var img = LoadHeaderLogo(writer, logoPath);
                    img.ScaleAbsolute(160f, 50f);
                    imageCell = new PdfPCell(img, false)
                    {
                        Colspan = 1,
                        Rowspan = 2,
                        Border = 0,
                        FixedHeight = 50f,
                        HorizontalAlignment = Element.ALIGN_RIGHT
                    };
                }
                upperTable.AddCell(imageCell);

                upperTable.AddCell(CreateCell(dbDoctor?.AdditionalInfo ?? "", "unbold", 2, "left", "description"));
                upperTable.AddCell(CreateCell("", "", 2, "right", "description"));
                upperTable.AddCell(CreateCell("", "unbold", 2, "left", "description"));
                upperTable.AddCell(CreateCell("", "", 2, "right", "description"));
                upperTable.AddCell(CreateCell("", "unbold", 2, "left", "description"));
                upperTable.AddCell(CreateCell("", "", 2, "right", "description"));

                string patientName = child.Name;
                string relation = child.FatherName;
                DateTime dob = child.DOB;
                string passport = child.CNIC;
                string city = child.City;
                string Nationality = child.Nationality;
                string mrNumber = child.City;
                string clinicName = child.Clinic.Name;
                string doctorDetails = child.Clinic.Doctor.DisplayName;
                string additionalInfo = child.Clinic.Doctor.AdditionalInfo;
                string clinicAddress = child.Clinic.Address;
                string clinicPhoneNumber = child.Clinic.PhoneNumber;
                string userPhoneNumber = "+" + dbChild.User.CountryCode + "-" + dbChild.User.MobileNumber;
                string userEmail = child.Email;
                string cnic= child.CNIC;
                document.Add(upperTable);
                Font greenFont = FontFactory.GetFont(FontFactory.HELVETICA_BOLD, 11,new BaseColor(0, 100, 0));
                Paragraph title = new Paragraph($"IMMUNIZATION RECORD (MR No: {MrNumber(childId)})", greenFont);
                title.Alignment = Element.ALIGN_CENTER;
                document.Add(title);
                var patientTable = new PdfPTable(4) { WidthPercentage = 100 };
                patientTable.SetWidths(new float[] { 2, 2, 2, 2 });
                patientTable.DefaultCell.BorderColor = new BaseColor(159, 226, 191);
                patientTable.DefaultCell.BorderWidth = 0.5f;
                var cellFontBold = FontFactory.GetFont(FontFactory.HELVETICA_BOLD, 10);
                var cellFontNormal = FontFactory.GetFont(FontFactory.HELVETICA, 10);
                patientTable.AddCell(CreateCell1("Name:", cellFontBold, new BaseColor(159, 226, 191)));
                patientTable.AddCell(CreateCell1(patientName, cellFontNormal, BaseColor.White));
                patientTable.AddCell(CreateCell1("S/D/W/o:", cellFontBold, new BaseColor(159, 226, 191)));
                patientTable.AddCell(CreateCell1(relation, cellFontNormal, BaseColor.White));
                patientTable.AddCell(CreateCell1("Date of Birth:", cellFontBold, new BaseColor(159, 226, 191)));
                patientTable.AddCell(CreateCell1(dob.ToString("dd/MM/yyyy"), cellFontNormal, BaseColor.White));
                patientTable.AddCell(CreateCell1("Phone No:", cellFontBold, new BaseColor(159, 226, 191)));
                patientTable.AddCell(CreateCell1(userPhoneNumber, cellFontNormal, BaseColor.White));
                
                // Third row: Passport or CNIC (if available) and City (if available)
                if(cnic!=null && cnic != "")
                {
                    patientTable.AddCell(CreateCell1("Passport or CNIC:", cellFontBold, new BaseColor(159, 226, 191)));
                    patientTable.AddCell(CreateCell1(cnic, cellFontNormal, BaseColor.White));
                    
                    // Add city on same row if available, otherwise add empty cells
                    if(city != null && city != "")
                    {
                        patientTable.AddCell(CreateCell1("City:", cellFontBold, new BaseColor(159, 226, 191)));
                        patientTable.AddCell(CreateCell1(city, cellFontNormal, BaseColor.White));
                    }
                    else
                    {
                        patientTable.AddCell(CreateCell1("", cellFontNormal, BaseColor.White));
                        patientTable.AddCell(CreateCell1("", cellFontNormal, BaseColor.White));
                    }
                }
                else if(city != null && city != "")
                {
                    // If no CNIC/Passport but city exists, show city on third row
                    patientTable.AddCell(CreateCell1("City:", cellFontBold, new BaseColor(159, 226, 191)));
                    patientTable.AddCell(CreateCell1(city, cellFontNormal, BaseColor.White));
                    patientTable.AddCell(CreateCell1("", cellFontNormal, BaseColor.White));
                    patientTable.AddCell(CreateCell1("", cellFontNormal, BaseColor.White));
                }

                document.Add(new Paragraph(" ", FontFactory.GetFont(FontFactory.HELVETICA, 10)) { SpacingBefore = -10f });
                document.Add(patientTable);
                PdfPCell CreateCell1(string text, Font font, BaseColor backgroundColor)
                {
                    var cell = new PdfPCell(new Phrase(text, font))
                    {
                        BackgroundColor = backgroundColor,
                        BorderColor = BaseColor.Gray,
                        BorderWidth = 1f
                    };
                    return cell;
                }
               
                float[] widths = new float[] { 60f, 135f, 90f, 50f, 70f,70f,60f,60f };

                PdfPTable table = new PdfPTable(8);
                table.HorizontalAlignment = 0;
                table.TotalWidth = 510f;
                table.LockedWidth = true;
                table.SpacingBefore = 5;
                table.SetWidths(widths);
                BaseColor lightGreen = new BaseColor(144, 238, 144);
                table.AddCell(CreateCell("Age", "LightGreen", 1, "center", "scheduleRecords"));
                table.AddCell(CreateCell("Vaccine", "LightGreen", 1, "center", "scheduleRecords"))                                                                           ;
                table.AddCell(CreateCell("Brand", "LightGreen", 1, "center", "scheduleRecords"));
                table.AddCell(CreateCell("Status", "LightGreen", 1, "center", "scheduleRecords"));
                table.AddCell(CreateCell("Date", "LightGreen", 1, "center", "scheduleRecords"));
                table.AddCell(CreateCell("Weight", "LightGreen", 1, "center", "scheduleRecords"));
                table.AddCell(CreateCell("Height", "LightGreen", 1, "center", "scheduleRecords"));
                table.AddCell(CreateCell("OFC/BMI", "LightGreen", 1, "center", "scheduleRecords"));

                var flu1Date = "";
                var flu2Date = "";
                var flu3Date = "";
                var flu1Brand = "";
                var flu2Brand = "";
                var flu3Brand = "";
                var flu1GivenDate = "";
                var flu2GivenDate = "";
                var flu3GivenDate = "";
                string flustatus1 = "";
                string flustatus2 = "";
                string flustatus3 = "";

                var type1Date = "";
                var type2Date = "";
                var type3Date = "";
                var type1Brand = "";
                var type2Brand = "";
                var type3Brand = "";
                var type1GivenDate = "";
                var type2GivenDate = "";
                var type3GivenDate = "";
                string typestatus1 = "";
                string typestatus2 = "";
                string typestatus3 = "";

                var vit1Date = "";
                var vit2Date = "";
                var vit3Date = "";
                var vit1Brand = "";
                var vit2Brand = "";
                var vit3Brand = "";
                var vit1GivenDate = "";
                var vit2GivenDate = "";
                var vit3GivenDate ="";
                string vitstatus1 = "";
                string vitstatus2 = "";
                string vitstatus3 = "";

                bool hasvitDone = false;
                bool hasFluDone = false;
                bool hasTyphoidDone = false;
                bool hasVitaminA = false; // Track if any non-skipped Vitamin A exists
                bool type = false;
                // EPI Plus children never use the doctor's generic per-clinic template dates for
                // grouping/ordering/labeling schedule rows — every row was already dated correctly
                // (real EPI-programme age offset, or today/today+Nd for clinic top-ups) by
                // InsertEpiHistoryDoses/InsertEpiClinicTopUps. Falling back to the doctor template's
                // GapInDays here (as regular children do) mislabels rows under whatever generic age
                // bracket the doctor's own template happens to use for the same DoseId — e.g. a
                // same-day PCV clinic top-up getting bucketed under "10 Weeks" because that's when
                // the doctor's template schedules PCV for a newborn.
                bool isEpiPlus = dbChild.IsEPIDone == true;
                HashSet<string> addedAges = new HashSet<string>();
                string previousAgeLabel = null;
                var infiniteVaccineNames = new[] { "Typhoid", "Flu", "Vitamin A" };
                var selectedInfiniteDoses = infiniteVaccineNames
                    .Select(name =>
                    {
                        var given = dbSchedules
                            .Where(s => s.IsSkip != true && s.IsDone == true 
                            && s.Dose.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase))
                            .OrderBy(s => s.GivenDate ?? s.Date)
                            .FirstOrDefault();
                        if (given != null) return given;

                        var due = dbSchedules
                            .Where(s => s.IsSkip != true && s.IsDone == false 
                            && s.Dose.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase))
                            .OrderBy(s => s.Date)
                            .FirstOrDefault();
                        return due;
                    })
                    .Where(s => s != null)
                    .ToList();

                var orderedDbSchedules = dbSchedules
                    .Where(s =>
                    {
                        if (s.IsSkip == true)
                            return false;

                        bool isInfinite = infiniteVaccineNames.Any(name =>
                            s.Dose.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase));

                        if (isInfinite)
                        {
                            return selectedInfiniteDoses.Any(x => x.Id == s.Id);
                        }
                        return true;
                    })
                    .OrderBy(s => {
                        var ds = !isEpiPlus ? child1?.Clinic?.Doctor?.DoctorSchedules
                            ?.FirstOrDefault(x => x.DoseId == s.DoseId) : null;
                        return ds != null ? calculateDate(child1.DOB, ds.GapInDays) : s.Date;
                    })
                    .ToList();

                var lastGivenInfiniteDoses = dbSchedules
                    .Where(s => s.IsSkip != true && s.IsDone == true && infiniteVaccineNames.Any(name =>
                        s.Dose.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)))
                    .GroupBy(s => infiniteVaccineNames.First(name =>
                        s.Dose.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)))
                    .Select(g => g.OrderByDescending(s => s.GivenDate ?? s.Date).First())
                    .ToList();

                var dueInfiniteDoses = dbSchedules
                    .Where(s => s.IsSkip != true && s.IsDone == false && infiniteVaccineNames.Any(name =>
                        s.Dose.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)))
                    .GroupBy(s => infiniteVaccineNames.First(name =>
                        s.Dose.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)))
                    .Select(g => g.OrderBy(s => s.Date).First())
                    .ToList();
                
                var otherInfiniteDoses = lastGivenInfiniteDoses
                    .Concat(dueInfiniteDoses)
                    .OrderBy(s => s.Dose.Name)
                    .ThenBy(s => s.GivenDate ?? s.Date)
                    .ToList();

                var lastTyphoid = lastGivenInfiniteDoses
                    .FirstOrDefault(s => s.Dose.Name.StartsWith("Typhoid", StringComparison.OrdinalIgnoreCase));
                if (lastTyphoid != null)
                {
                    typestatus1 = GetStatus(lastTyphoid);
                    type1GivenDate = lastTyphoid.GivenDate?.ToString("dd/MM/yyyy");
                    type1Brand = lastTyphoid.Brand?.Name ?? "OHF";
                }

                var lastFlu = lastGivenInfiniteDoses
                    .FirstOrDefault(s => s.Dose.Name.StartsWith("Flu", StringComparison.OrdinalIgnoreCase));
                if (lastFlu != null)
                {
                    flustatus1 = GetStatus(lastFlu);
                    flu1GivenDate = lastFlu.GivenDate?.ToString("dd/MM/yyyy");
                    flu1Brand = lastFlu.Brand?.Name ?? "OHF";
                }

                var lastVitA = lastGivenInfiniteDoses
                    .FirstOrDefault(s => s.Dose.Name.StartsWith("Vitamin A", StringComparison.OrdinalIgnoreCase));
                if (lastVitA != null)
                {
                    vitstatus1 = GetStatus(lastVitA);
                    vit1GivenDate = lastVitA.GivenDate?.ToString("dd/MM/yyyy");
                    vit1Brand = lastVitA.Brand?.Name ?? "OHF";
                    hasVitaminA = true; // Mark that we have Vitamin A data
                }

                string GetStatusColor(string status)
                {
                    switch (status)
                    {
                        case "Given": return "#008000"; 
                        case "Missed": return "#FF0000"; 
                        case "Due": return "#808080"; 
                        case "Disease": return "#808080"; 
                        default: return "#808080";
                    }
                }

                // EPI Plus history rows always print under one of these six fixed age labels,
                // never a dynamically computed one - this age skeleton has been the same for
                // decades regardless of which antigens a given DOB bracket actually received
                // (user, 2026-08-07). Everything NOT in this list (i.e. every clinic top-up /
                // catch-up row) collapses into a single "Catch Up Vaccines" bucket below them,
                // one merged Age cell spanning every catch-up visit - not a per-dose age lookup.
                var epiFixedAgeDays = new (int Days, string Label)[]
                {
                    (0, "At Birth"), (42, "6 Weeks"), (70, "10 Weeks"),
                    (98, "14 Weeks"), (274, "9 Months"), (395, "15 Months"),
                };
                const string catchUpLabel = "Catch Up Vaccines";
                string NearestEpiFixedLabel(int ageDays)
                {
                    return epiFixedAgeDays
                        .OrderBy(a => Math.Abs(a.Days - ageDays))
                        .First().Label;
                }
                // Every DoseId InsertEpiHistoryDoses can ever insert (union of every DOB-bracket
                // branch, since any given child only hits some of them) - membership in this set,
                // not IsDone, is what decides "this row belongs under a fixed EPI age label".
                // IsDone only decides the row's printed Given/Due/Missed status (GetStatus below),
                // never which age bucket it prints in - a "Schedule Only" child's history rows are
                // all IsDone=false but must still land under At Birth/6 Weeks/etc., not collapse
                // into Catch Up Vaccines alongside real clinic top-ups.
                var epiHistoryDoseIds = new HashSet<long>
                {
                    1, 3, 102,          // At Birth: BCG, OPV, HepB
                    34, 35, 36,         // Combo 6/10/14wk (post-2002 Hib-inclusive formulation)
                    159, 160, 161,      // Combo 6/10/14wk (pre-2002 no-Hib formulation)
                    153, 154,           // IPV
                    64, 65,             // Rota
                    113, 114,           // Measles/MR (post-2020-10-01 bracket)
                    151, 152,           // Measles/MR (pre-2020-10-01 bracket)
                    30,                 // TCV (shares Typhoid's DoseId)
                    41, 42, 43,         // PCV
                };

                var groupedSchedules = orderedDbSchedules
                    .GroupBy(s => {
                        if (isEpiPlus)
                        {
                            if (!epiHistoryDoseIds.Contains(s.DoseId)) return catchUpLabel;
                            var histAgeDays = ((s.GivenDate ?? s.Date) - child1.DOB).Days;
                            return NearestEpiFixedLabel(histAgeDays);
                        }
                        var ds = child1?.Clinic?.Doctor?.DoctorSchedules
                            ?.FirstOrDefault(x => x.DoseId == s.DoseId);
                        if (ds != null)
                            return GetYearOrMonthFromDaysSchedule(ds.GapInDays);
                        var ageDays = (s.Date - child1.DOB).Days;
                        return GetYearOrMonthFromDaysSchedule(ageDays);
                    })
                    .OrderBy(g => {
                        if (isEpiPlus)
                        {
                            if (g.Key == catchUpLabel) return (double)int.MaxValue;
                            return (double)Array.FindIndex(epiFixedAgeDays, a => a.Label == g.Key);
                        }
                        var first = g.First();
                        var ds = child1?.Clinic?.Doctor?.DoctorSchedules
                            ?.FirstOrDefault(x => x.DoseId == first.DoseId);
                        return ds != null ? (double)calculateDate(child1.DOB, ds.GapInDays).Ticks : (double)first.Date.Ticks;
                    });
                 Console.WriteLine($"Dose Name: {groupedSchedules.Select(g => g.Key).FirstOrDefault()}");
                
                string GetStatus(Schedule dbSchedule)
                {
                    if (dbSchedule.IsDone == true && dbSchedule.IsDisease != true && dbSchedule.Due2EPI != true)
                        return "Given";
                    else if (dbSchedule.IsDone == false && dbSchedule.IsDisease != true && !checkForMissed(dbSchedule.Date))
                        return "Due";
                    else if (dbSchedule.IsDone == false && dbSchedule.IsDisease != true && checkForMissed(dbSchedule.Date))
                        return "Missed";
                    else
                        return "Disease";
                }

               Font GetStatusFont(string status)
                {
                    string colorHex = GetStatusColor(status);
                    // Remove '#' and parse RGB
                    int r = int.Parse(colorHex.Substring(1, 2), System.Globalization.NumberStyles.HexNumber);
                    int g = int.Parse(colorHex.Substring(3, 2), System.Globalization.NumberStyles.HexNumber);
                    int b = int.Parse(colorHex.Substring(5, 2), System.Globalization.NumberStyles.HexNumber);
                    BaseColor color = new BaseColor(r, g, b);
                    return FontFactory.GetFont(FontFactory.HELVETICA, 11, color);
                }

                var upperTableDates = new HashSet<string>();
                foreach (var group in groupedSchedules)
                {
                bool isFirstRow = true;
                int rowSpanCount = group.Count();
                foreach (var dbSchedule in group)
                {            
                        Paragraph p = new Paragraph();
                        count++;
                        Font font = FontFactory.GetFont(FontFactory.HELVETICA, 10);
                        Font rangevaluefont = FontFactory.GetFont(FontFactory.HELVETICA, 9);
                        Font boldfont = FontFactory.GetFont(FontFactory.HELVETICA, 10, Font.BOLD);
                        Font rangevaluefont1 = FontFactory.GetFont(FontFactory.HELVETICA, 8);
                        Font rangefont = FontFactory.GetFont(FontFactory.HELVETICA, 6);
                        Font boldfont1 = FontFactory.GetFont(FontFactory.HELVETICA, 10, Font.BOLD, new BaseColor(0, 128, 0));
                        Font italicfont = FontFactory.GetFont(FontFactory.HELVETICA, 10, Font.ITALIC);
                        Font italicfont1 = FontFactory.GetFont(FontFactory.HELVETICA, 10, Font.ITALIC, new BaseColor(255, 0, 0));
                        {
                             if (isFirstRow)
                              {
                                  // "Catch Up Vaccines" prints bold and rotated 90° (reading
                                  // bottom-to-top) in its merged Age cell, per the user's
                                  // handwritten reference sheet - every other fixed age label
                                  // (At Birth, 6 Weeks, etc.) stays horizontal at the normal size.
                                  bool isCatchUpCell = isEpiPlus && group.Key == catchUpLabel;
                                  Font ageCellFont = isCatchUpCell
                                      ? FontFactory.GetFont(FontFactory.HELVETICA_BOLD, 16)
                                      : font;
                                  PdfPCell ageCell = new PdfPCell(new Phrase(group.Key, ageCellFont));
                                  ageCell.Rowspan = rowSpanCount;
                                  ageCell.VerticalAlignment = Element.ALIGN_MIDDLE;
                                  ageCell.HorizontalAlignment = Element.ALIGN_CENTER;
                                  ageCell.BorderColor = GrayColor.LightGray;
                                  if (isCatchUpCell) ageCell.Rotation = 90;
                                  table.AddCell(ageCell);
                                  isFirstRow = false;
                              }
                           
                            // "TCV" only labels the genuine EPI-history Typhoid row (DoseId 30,
                            // IsDone=true) for a child whose DOB is on/after the real EPI-TCV
                            // introduction cutoff (matches InsertEpiHistoryDoses' own gate exactly).
                            // The always-added generic catch-up Typhoid row (IsDone=false) is a
                            // completely separate, ordinary Typhoid dose - EPI never gave TCV to
                            // this child, so it must print "Typhoid", never "TCV".
                            bool isGenuineEpiTcv = dbChild.IsEPIDone == true && dbSchedule.DoseId == 30
                                && dbSchedule.IsDone == true && dbChild.DOB.Date >= new DateTime(2020, 4, 1);
                            string doseDisplayName = isGenuineEpiTcv
                                ? "TCV"
                                : System.Text.RegularExpressions.Regex.Replace(dbSchedule.Dose.Name, @"\s+\d+$", "");
                            PdfPCell dosenameCell = new PdfPCell(new Phrase(doseDisplayName, rangevaluefont));
                            dosenameCell.HorizontalAlignment = Element.ALIGN_LEFT;
                            dosenameCell.BorderColor = GrayColor.LightGray;
                            table.AddCell(dosenameCell);

                            string brandName = "";
                            if (dbSchedule.BrandId != null && dbSchedule.IsDone != false)
                            {
                                brandName = dbSchedule.Brand.Name.ToString();
                            }
                            else if (dbSchedule.BrandId == null && dbSchedule.IsDone != false && dbSchedule.IsDisease != true)
                            {
                                brandName = "OHF*";
                            }

                            // widths[] are ratios scaled to TotalWidth=510f (90/595*510 ≈ 77pt), not literal points.
                            Font brandFont = FontFactory.GetFont(FontFactory.HELVETICA, ShrinkToFit(brandName, 10f, 73f));
                            PdfPCell brandCell = new PdfPCell(new Phrase(brandName, brandFont));
                            brandCell.HorizontalAlignment = Element.ALIGN_LEFT;
                            brandCell.BorderColor = GrayColor.LightGray;
                            brandCell.NoWrap = true;
                            table.AddCell(brandCell);

                            if (dbSchedule.IsDone == true && dbSchedule.IsDisease != true && dbSchedule.Due2EPI != true)
                            {
                                // For EPI Plus children, every IsDone==true row in this main
                                // history table was set that way by InsertEpiHistoryDoses -
                                // InsertEpiClinicTopUps never marks anything Done. So any such row
                                // here is by construction real EPI-programme history, not a dose
                                // this clinic administered - label it "EPI-given" instead of
                                // "Given" so the two are never confused on the printed record.
                                string givenLabel = isEpiPlus ? "EPI-given" : "Given";
                                // "EPI-given" is wider than "Given"/"Missed"/"Due" and this
                                // column's real width is only ~43pt (widths[] is a ratio, not
                                // literal points - 50/595 of TotalWidth=510f). Measured directly
                                // against the actual Helvetica-Bold metrics this cell uses
                                // (accounting for ~4pt of cell padding): 8.5pt is the largest size
                                // that keeps "EPI-given" on one line without overflowing into the
                                // Date column. Earlier attempts guessed at maxWidth/NoWrap without
                                // measuring and made it worse (still overflowed, then wrapped
                                // messily) - this value was verified with a standalone script using
                                // the same BaseFont.GetWidthPoint call ShrinkToFit relies on.
                                Font givenFont = isEpiPlus
                                    ? FontFactory.GetFont(FontFactory.HELVETICA_BOLD, 8.5f, new BaseColor(0, 128, 0))
                                    : boldfont1;
                                PdfPCell statusCell = new PdfPCell(new Phrase(givenLabel, givenFont));
                                statusCell.HorizontalAlignment = Element.ALIGN_LEFT;
                                statusCell.BorderColor = GrayColor.LightGray;
                                statusCell.NoWrap = true;
                                table.AddCell(statusCell);
                            }
                            else if (dbSchedule.IsDone == true && dbSchedule.IsDisease != true && dbSchedule.Due2EPI == true)
                            {
                                PdfPCell statusCell = new PdfPCell(new Phrase("By EPI", font));
                                statusCell.HorizontalAlignment = Element.ALIGN_LEFT;
                                statusCell.BorderColor = GrayColor.LightGray;
                                statusCell.NoWrap = true;
                                table.AddCell(statusCell);
                            }
                            else if (dbSchedule.IsDone == false && dbSchedule.IsDisease != true &&
                                        !checkForMissed(dbSchedule.Date))
                            {
                                PdfPCell statusCell = new PdfPCell(new Phrase("Due", font));
                                statusCell.HorizontalAlignment = Element.ALIGN_LEFT;
                                statusCell.BorderColor = GrayColor.LightGray;
                                statusCell.NoWrap = true;
                                table.AddCell(statusCell);
                            }
                            else if (dbSchedule.IsDone == false && dbSchedule.IsDisease != true &&
                                        checkForMissed(dbSchedule.Date))
                            {
                                PdfPCell statusCell = new PdfPCell(new Phrase("Missed", italicfont1));
                                statusCell.HorizontalAlignment = Element.ALIGN_LEFT;
                                statusCell.BorderColor = GrayColor.LightGray;
                                statusCell.NoWrap = true;
                                table.AddCell(statusCell);
                            }
                            else
                            {
                                PdfPCell statusCell = new PdfPCell(new Phrase("Disease", font));
                                statusCell.HorizontalAlignment = Element.ALIGN_LEFT;
                                statusCell.BorderColor = GrayColor.LightGray;
                                statusCell.NoWrap = true;
                                table.AddCell(statusCell);
                            }

                            if (dbSchedule.IsDone == true && dbSchedule.IsDisease != true && dbSchedule.Due2EPI != true)
                            {
                                PdfPCell dateCell = new PdfPCell(new Phrase(dbSchedule.GivenDate?.ToString("dd/MM/yyyy") ?? "", font));
                                dateCell.HorizontalAlignment = Element.ALIGN_LEFT;
                                dateCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(dateCell);
                                string dateStr = dbSchedule.GivenDate?.ToString("dd/MM/yyyy") ?? "";
                                if (!string.IsNullOrEmpty(dateStr))
                                    upperTableDates.Add(dateStr);
                            }
                            else if (dbSchedule.IsDisease == true)
                            {
                                PdfPCell dateCell = new PdfPCell(new Phrase(DiseaseYearLabel(dbSchedule) + " Y", font));
                                dateCell.HorizontalAlignment = Element.ALIGN_LEFT;
                                dateCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(dateCell);
                                //  string dateStr = dbSchedule.Date.Date.ToString("dd/MM/yyyy");
                                // if (!string.IsNullOrEmpty(dateStr))
                                //     upperTableDates.Add(dateStr);
                            }
                            else
                            {
                                PdfPCell dateCell = new PdfPCell(new Phrase(dbSchedule.Date.Date.ToString("dd/MM/yyyy"), font));
                                dateCell.HorizontalAlignment = Element.ALIGN_LEFT;
                                dateCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(dateCell);
                                //  string dateStr = dbSchedule.Date.Date.ToString("dd/MM/yyyy");
                                // if (!string.IsNullOrEmpty(dateStr))
                                //     upperTableDates.Add(dateStr);
                            }
                            if (dbSchedule.IsDone == true && dbSchedule.IsDisease != true && dbSchedule.Due2EPI != true)
                            {
                                DateTime currentDate = Pkt.NowWall();
                                var ageInMonths = Convert.ToInt32((dbSchedule.GivenDate?.Date.Year - dbChild.DOB.Date.Year) * 12 +
                                                                    dbSchedule.GivenDate?.Date.Month - dbChild.DOB.Date.Month +
                                                                    (dbSchedule.GivenDate?.Day >= dbChild.DOB.Date.Day ? 0
                                                                    : -1));
                                NormalRange normalrange =
                                    _db.NormalRanges.Where(x => x.Age == ageInMonths && x.Gender == Gender).FirstOrDefault();

                                Paragraph pw = new Paragraph("", rangevaluefont);
                                if (dbSchedule.Weight > 0)
                                {
                                    pw.Add(new Chunk(dbSchedule.Weight.ToString(), rangevaluefont));
                                    if (normalrange != null) pw.Add(new Chunk(" (" + normalrange.WeightMin + "-" + normalrange.WeightMax + ")", rangefont));
                                }

                                PdfPCell weightCell = new PdfPCell(pw);
                                weightCell.HorizontalAlignment = Element.ALIGN_CENTER;
                                weightCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(weightCell);

                                Paragraph ph = new Paragraph("", rangevaluefont);
                                if (dbSchedule.Height > 0)
                                {
                                    ph.Add(new Chunk(dbSchedule.Height.ToString(), rangevaluefont));
                                    if (normalrange != null) ph.Add(new Chunk(" (" + normalrange.HeightMin + "-" + normalrange.HeightMax + ")", rangefont));
                                }

                                PdfPCell heightCell = new PdfPCell(ph);
                                heightCell.HorizontalAlignment = Element.ALIGN_CENTER;
                                heightCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(heightCell);

                                // Use smaller fonts for OFC/BMI to fit in one line
                                Font ofcValueFont = FontFactory.GetFont(FontFactory.HELVETICA, 7);
                                Font ofcRangeFont = FontFactory.GetFont(FontFactory.HELVETICA, 5);
                                
                                Paragraph pc = new Paragraph("", ofcValueFont);
                                if (dbSchedule.Circle > 0 && ageInMonths < 25)
                                {
                                    pc.Add(new Chunk(dbSchedule.Circle.ToString(), ofcValueFont));
                                    if (normalrange != null) pc.Add(new Chunk(" (" + normalrange.OfcMin + "-" + normalrange.OfcMax + ")", ofcRangeFont));
                                }

                                if (dbSchedule.Height > 0 && dbSchedule.Weight > 0 && ageInMonths > 24)
                                {
                                    double BMI = (double)(dbSchedule.Weight / (dbSchedule.Height * dbSchedule.Height / 10000));
                                    BMI = Math.Round(BMI, 1);
                                    pc.Add(new Chunk(BMI.ToString(), ofcValueFont));
                                    if (normalrange != null) pc.Add(new Chunk(" (" + normalrange.OfcMin + "-" + normalrange.OfcMax + ")", ofcRangeFont));
                                }
                                PdfPCell circleCell = new PdfPCell(pc);
                                circleCell.HorizontalAlignment = Element.ALIGN_CENTER;
                                circleCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(circleCell);
                            }
                            else
                            {
                                PdfPCell weightCell = new PdfPCell(new Phrase("", font));
                                weightCell.HorizontalAlignment = Element.ALIGN_CENTER;
                                weightCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(weightCell);

                                PdfPCell heightCell = new PdfPCell(new Phrase("", font));
                                heightCell.HorizontalAlignment = Element.ALIGN_CENTER;
                                heightCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(heightCell);

                                PdfPCell circleCell = new PdfPCell(new Phrase("", font));
                                circleCell.HorizontalAlignment = Element.ALIGN_CENTER;
                                circleCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(circleCell);
                            }
                    }
                }

                foreach (var dbSchedule in dueInfiniteDoses)
                {
                    if (dbSchedule.Dose.Name.StartsWith("Flu"))
                    {
                        hasFluDone = true;
                            if (String.IsNullOrEmpty(flu2GivenDate))
                            { 
                                if (dbSchedule.IsDone == true && dbSchedule.IsDisease != true && dbSchedule.Due2EPI != true)
                                {
                                    flustatus2 = "Given";
                                }
                                else if (dbSchedule.IsDone == false && dbSchedule.IsDisease != true && !checkForMissed(dbSchedule.Date))
                                {
                                    flustatus2 = "Due";
                                }
                                else if (dbSchedule.IsDone == false && dbSchedule.IsDisease != true && checkForMissed(dbSchedule.Date))
                                {
                                   flustatus2 = "Missed";
                                }
                                else
                                {
                                    flustatus2 = "Disease";
                                }
                                if (dbSchedule.IsDone == true)
                                {
                                    flu2GivenDate = dbSchedule.GivenDate?.Date.ToString("dd/MM/yyyy");
                                }
                                else
                                {
                                    flu2GivenDate = dbSchedule.Date.Date.ToString("dd/MM/yyyy");
                                }
                                flu2Brand = dbSchedule.Brand?.Name.ToString();
                            }
                    }

                    if (dbSchedule.Dose.Name.StartsWith("Typhoid"))
                    {
                        hasTyphoidDone = true;
                            if (String.IsNullOrEmpty(type2GivenDate))
                            {
                            if (dbSchedule.IsDone == true && dbSchedule.IsDisease != true && dbSchedule.Due2EPI != true)
                            {
                                typestatus2 = "Given";
                            }
                            else if (dbSchedule.IsDone == false && dbSchedule.IsDisease != true && !checkForMissed(dbSchedule.Date))
                            {
                                typestatus2 = "Due";
                            }
                            else if (dbSchedule.IsDone == false && dbSchedule.IsDisease != true && checkForMissed(dbSchedule.Date))
                            {
                               typestatus2 = "Missed";
                            }
                            else
                            {
                                typestatus2 = "Disease";
                            }
                            if (dbSchedule.IsDone == true )
                            {
                                type2GivenDate = dbSchedule.GivenDate?.Date.ToString("dd/MM/yyyy");
                            }
                            else
                            {
                                type2GivenDate = dbSchedule.Date.Date.ToString("dd/MM/yyyy");
                            }
                                type2Brand = dbSchedule.Brand?.Name.ToString();
                            }
                    }

                    if (dbSchedule.Dose.Name.StartsWith("Vitamin A"))
                    {
                        hasvitDone = true;
                        hasVitaminA = true; // Mark that we have Vitamin A data
                            if (String.IsNullOrEmpty(vit2GivenDate))
                            {
                            if (dbSchedule.IsDone == true && dbSchedule.IsDisease != true && dbSchedule.Due2EPI != true)
                            {
                                vitstatus2 = "Given";
                            }
                            else if (dbSchedule.IsDone == false && dbSchedule.IsDisease != true && !checkForMissed(dbSchedule.Date))
                            {
                                vitstatus2 = "Due";
                            }
                            else if (dbSchedule.IsDone == false && dbSchedule.IsDisease != true && checkForMissed(dbSchedule.Date))
                            {
                               vitstatus2 = "Missed";
                            }
                            else
                            {
                                vitstatus2 = "Disease";
                            }
                            if (dbSchedule.IsDone == true )
                            {
                                vit2GivenDate = dbSchedule.GivenDate?.Date.ToString("dd/MM/yyyy");
                            }
                            else
                            {
                                vit2GivenDate = dbSchedule.Date.Date.ToString("dd/MM/yyyy");
                            }
                                vit2Brand = dbSchedule.Brand?.Name.ToString();
                            }
                    }
                }
                }
                document.Add(table);
                // if ( !string.IsNullOrEmpty(type1GivenDate) ||
                //      !string.IsNullOrEmpty(type2GivenDate) ||
                //      !string.IsNullOrEmpty(type3GivenDate) ||
                //      !string.IsNullOrEmpty(flu1GivenDate) ||
                //      !string.IsNullOrEmpty(flu2GivenDate) ||
                //      !string.IsNullOrEmpty(flu3GivenDate)||
                //      !string.IsNullOrEmpty(vit1GivenDate) ||
                //      !string.IsNullOrEmpty(vit2GivenDate) ||
                //      !string.IsNullOrEmpty(vit3GivenDate))
                // {
                float[] lowerwidths2 = new float[] { 85f,85f, 85f, 85f, 85f, 85f };
                PdfPTable lowertable2 = new PdfPTable(6);
                lowertable2.HorizontalAlignment = 0;
                lowertable2.TotalWidth = 510f;
                lowertable2.LockedWidth = true;
                lowertable2.SpacingBefore = 10;
                lowertable2.SetWidths(lowerwidths2);
                lowertable2.AddCell(CreateCell("", "LightGreen", 1, "center", "scheduleRecords"));
                lowertable2.AddCell(CreateCell("Last Dose", "LightGreen", 3, "center", "scheduleRecords"));
                lowertable2.AddCell(CreateCell("Next Dose", "LightGreen", 2, "center", "scheduleRecords"));
                lowertable2.AddCell(CreateCell("Vaccine", "LightGreen", 1, "center", "scheduleRecords"));
                lowertable2.AddCell(CreateCell("Status", "LightGreen", 1, "center", "scheduleRecords"));
                lowertable2.AddCell(CreateCell("Date", "LightGreen", 1, "center", "scheduleRecords"));
                lowertable2.AddCell(CreateCell("Brand", "LightGreen", 1, "center", "scheduleRecords"));
                lowertable2.AddCell(CreateCell("Status", "LightGreen", 1, "center", "scheduleRecords"));
                lowertable2.AddCell(CreateCell("Date", "LightGreen", 1, "center", "scheduleRecords"));
                lowertable2.AddCell(CreateCell("Flu", "", 1, "center", "scheduleRecords")); 

                if (!string.IsNullOrEmpty(flu1GivenDate)){
                lowertable2.AddCell(new PdfPCell(new Phrase(flustatus1, GetStatusFont(flustatus1))) {
                    HorizontalAlignment = Element.ALIGN_CENTER,
                    FixedHeight = 15f,
                    BorderColor = GrayColor.LightGray,
                    BorderWidth = 1f
                });
                lowertable2.AddCell(CreateCell(flu1GivenDate, "", 1, "center", "scheduleRecords"));
                lowertable2.AddCell(CreateBrandCell(flu1Brand, 81f));
                }
                else
                {
                    lowertable2.AddCell(CreateCell("", "", 1, "center", "scheduleRecords"));
                    lowertable2.AddCell(CreateCell("", "", 1, "center", "scheduleRecords"));
                    lowertable2.AddCell(CreateCell("", "", 1, "center", "scheduleRecords"));
                }
                
                if (hasFluDone && !string.IsNullOrEmpty(flu2GivenDate)){
                    lowertable2.AddCell(new PdfPCell(new Phrase(flustatus2, GetStatusFont(flustatus2))) {
                    HorizontalAlignment = Element.ALIGN_CENTER,
                    FixedHeight = 15f,
                    BorderColor = GrayColor.LightGray,
                    BorderWidth = 1f
                });
                lowertable2.AddCell(CreateCell(flu2GivenDate, "", 1, "center", "scheduleRecords"));
                }
                else
                {
                    lowertable2.AddCell(CreateCell("", "", 1, "center", "scheduleRecords"));
                    lowertable2.AddCell(CreateCell("", "", 1, "center", "scheduleRecords"));
                }

                lowertable2.AddCell(CreateCell("Typhoid", "", 1, "center", "scheduleRecords")); 
                if (!string.IsNullOrEmpty(type1GivenDate)){
                   lowertable2.AddCell(new PdfPCell(new Phrase(typestatus1, GetStatusFont(typestatus1)))
                    {
                        HorizontalAlignment = Element.ALIGN_CENTER,
                        FixedHeight = 15f,
                        BorderColor = GrayColor.LightGray, 
                        // BorderWidth = 1f              
                    });
                lowertable2.AddCell(CreateCell(type1GivenDate, "", 1, "center", "scheduleRecords"));
                lowertable2.AddCell(CreateBrandCell(type1Brand, 81f));
                }
                else
                {
                    lowertable2.AddCell(CreateCell("", "", 1, "center", "scheduleRecords"));
                    lowertable2.AddCell(CreateCell("", "", 1, "center", "scheduleRecords"));
                    lowertable2.AddCell(CreateCell("", "", 1, "center", "scheduleRecords"));
                }

                if (hasTyphoidDone && !string.IsNullOrEmpty(type2GivenDate)){
                lowertable2.AddCell(new PdfPCell(new Phrase(typestatus2, GetStatusFont(typestatus2))) {
                    HorizontalAlignment = Element.ALIGN_CENTER,
                    FixedHeight = 15f,
                    BorderColor = GrayColor.LightGray, 
                });
                lowertable2.AddCell(CreateCell(type2GivenDate, "", 1, "center", "scheduleRecords"));
                }
                else
                {       
                    lowertable2.AddCell(CreateCell("", "", 1, "center", "scheduleRecords"));
                    lowertable2.AddCell(CreateCell("", "", 1, "center", "scheduleRecords"));
                }

                // Only show Vitamin A row if there are non-skipped Vitamin A doses
                if (hasVitaminA)
                {
                    lowertable2.AddCell(CreateCell("Vitamin A", "", 1, "center", "scheduleRecords"));
                    if (!string.IsNullOrEmpty(vit1GivenDate) && !upperTableDates.Contains(vit2GivenDate)) { 
                    lowertable2.AddCell(new PdfPCell(new Phrase(vitstatus1, GetStatusFont(vitstatus1))) {
                        HorizontalAlignment = Element.ALIGN_CENTER,
                        FixedHeight = 15f,
                        BorderColor = GrayColor.LightGray, 
                    });
                    lowertable2.AddCell(CreateCell(vit1GivenDate, "", 1, "center", "scheduleRecords"));
                    lowertable2.AddCell(CreateBrandCell(vit1Brand, 81f));
                    }
                    else
                    {
                        lowertable2.AddCell(CreateCell("", "", 1, "center", "scheduleRecords"));
                        lowertable2.AddCell(CreateCell("", "", 1, "center", "scheduleRecords"));
                        lowertable2.AddCell(CreateCell("", "", 1, "center", "scheduleRecords"));
                    }

                    if (!string.IsNullOrEmpty(vit2GivenDate)){ 
                    lowertable2.AddCell(new PdfPCell(new Phrase(vitstatus2, GetStatusFont(vitstatus2))) {
                        HorizontalAlignment = Element.ALIGN_CENTER,
                        FixedHeight = 15f
                    });
                    lowertable2.AddCell(CreateCell(vit2GivenDate, "", 1, "center", "scheduleRecords"));
                    }
                    else
                    {
                        lowertable2.AddCell(CreateCell("", "", 1, "center", "scheduleRecords"));
                        lowertable2.AddCell(CreateCell("", "", 1, "center", "scheduleRecords"));
                    }
                }
                document.Add(lowertable2);
                // }
                document.Close();
                output.Seek(0, SeekOrigin.Begin);
                return output;
            }
        }

        // The PDF a logged-in client downloads for their own / a family member's child. Same documents the clinic
        // prints: the travel certificate (given only) for Travel children, the schedule card otherwise.
        // Deliberately not a "*verif*" route: those are public by design (QR/officer flow), this one needs the owner's token.
        [Owns(OwnerKind.Child, "id")]
        [HttpGet("{id}/Download-PDF")]
        public IActionResult DownloadClientPdf(int id, string? layout = null, bool includeFuture = true)
        {
            var denied = DenyUnlessOwner(id);
            if (denied != null) return denied;
            var child = _db.Childs.Where(x => x.Id == id).FirstOrDefault();
            if (child == null)
            {
                return NotFound("Child not found");
            }
            if (IsTravelChild(child))
            {
                return TravelCertificateForClient(child);
            }
            // Custom children: only when the app asks for a layout; without one they keep the schedule card.
            if (IsCustomChild(child) && !string.IsNullOrEmpty(layout))
            {
                return CustomPdfForClient(child, layout, includeFuture);
            }
            var stream = CreateSchedulePdf(id);
            var fileName = FileNamePart(child.Name) + "_Schedule_" +
                           Pkt.NowWall().ToString("MMMM-dd-yyyy") + ".pdf";
            return File(stream, "application/pdf", fileName);
        }

        [Owns(OwnerKind.Child, "id")]
        [HttpGet("{id}/Download-Schedule-PDF")]
        public IActionResult GenerateVerifySchedule(int id)
        {
            var child = _db.Childs
                .Include(c => c.Schedules.Where(s => s.IsSkip != true)) // Exclude skipped schedules
                    .ThenInclude(s => s.Dose)
                .Include(c => c.Schedules.Where(s => s.IsSkip != true))
                    .ThenInclude(s => s.Brand)
                .Include(c => c.Clinic)
                    .ThenInclude(cl => cl.Doctor)
                .FirstOrDefault(c => c.Id == id);

            if (child == null)
            {
                return NotFound($"Child with ID {id} not found");
            }

            // Older parent apps still call this route to "download" - give Travel children the certificate, not this HTML summary.
            // With nothing given yet there is no certificate, so they keep getting the old summary rather than an error file.
            // The certificate itself is only for a signed-in owner; anyone else keeps the old summary page, exactly as before.
            if (IsTravelChild(child) && CallerOwnsChild(child.Id) && HasGivenDose(child.Id))
            {
                return TravelCertificateForClient(child);
            }
            // A signed-in owner (doctor, PA, parent) of any other child gets the real schedule PDF, the same file as
            // Download-PDF / ScheduleVerify: older doctor and assistant apps save this route as a .pdf. Anonymous callers
            // (QR scans) keep the HTML summary below.
            if (!IsTravelChild(child) && CallerOwnsChild(child.Id))
            {
                var pdf = CreateSchedulePdf(id);
                return File(pdf, "application/pdf", FileNamePart(child.Name) + "_Schedule_" + Pkt.NowWall().ToString("MMMM-dd-yyyy") + ".pdf");
            }

            var allSchedules = child.Schedules.OrderBy(s => s.Date).ToList();

           var fileUrl = $"https://myapi.vaccinationcentre.com/api/Child/{id}/Verification-Schedule-PDF";

            var vaccineRows = new StringBuilder();
            foreach (var schedule in allSchedules)
            {
                string status;
                if (schedule.IsDone == true && schedule.IsDisease != true && schedule.Due2EPI != true)
                {
                    status = "Given";
                }
                else if (schedule.IsDone == true && schedule.IsDisease != true && schedule.Due2EPI == true)
                {
                    status = "By EPI";
                }
                else if (schedule.IsDone == false && schedule.IsDisease != true && !checkForMissed(schedule.Date))
                {
                    status = "Due";
                }
                else if (schedule.IsDone == false && schedule.IsDisease != true && checkForMissed(schedule.Date))
                {
                    status = "Missed";
                }
                else
                {
                    status = "Disease";
                }

                vaccineRows.Append($@"
            <tr>
                <td>{schedule.Dose?.Name}</td>
                <td>{status}</td>
                <td>{schedule.Brand?.Name}</td>
                <td>{schedule.Manufacturer}</td>
                <td>{RouteSiteDisplay(schedule.Route, schedule.Site)}</td>
                <td>{schedule.Lot}</td>
                <td>{(schedule.IsDone == true ? schedule.GivenDate?.ToString("dd MMM yyyy") : schedule.Date.ToString("dd MMM yyyy"))}</td>
                <td>{GetYearOrMonthFromDays((int?)schedule.Validity ?? 0)}</td>
            </tr>");
            }

            string htmlContent = $@"
            <!DOCTYPE html>
            <html lang='en'>
            <head>
                <meta charset='UTF-8'>
                <title>Vaccination Record</title>
                <style>
                    body {{
                        font-family: Arial, sans-serif;
                        background-color: #f4f4f4;
                        padding: 20px;
                        margin: 0;
                    }}
                    .container {{
                        max-width: 800px;
                        margin: auto;
                        background-color: #fff;
                        padding: 20px;
                        border-radius: 10px;
                        box-shadow: 0 0 10px rgba(0,0,0,0.1);
                    }}
                    table {{
                        width: 100%;
                        border-collapse: collapse;
                        margin-bottom: 20px;
                    }}
                    th, td {{
                        padding: 6px;
                        border: 1px solid #ddd;
                        text-align: left;
                    }}
                    .success-box {{
                        background-color: #d4edda;
                        padding: 10px 15px;
                        border-left: 5px solid #28a745;
                        border-radius: 5px;
                        margin-bottom: 20px;
                    }}
                    /* REMOVING .fetch-btn style as it's no longer used */
                </style>
            </head>
            <body>
                <div class='container'>
                    <!-- Fetch Record Link (styled with radio button appearance) -->
                    <div style='padding: 15px; border-bottom: 1px solid #ddd;'>
                        <input type='radio' checked style='margin-right: 10px;'> <a href='{fileUrl}' target='_blank' style='text-decoration: none; color: inherit;'>Click here to fetch record</a>
                    </div>

                    <!-- Status -->
                    <div class='success-box'>
                        <strong>Status:</strong> {(child.IsInactive == true ? "Inactive" : "Vaccinated")}
                    </div>

                    <!-- Patient Info -->
                    <table>
                        <tr><td><strong>MR No.</strong></td><td>{MrNumber(child.Id)}</td></tr>
                        <tr><td><strong>Name</strong></td><td>{child.Name}</td></tr>
                        <tr><td><strong>S/D/W/o</strong></td><td>{child.FatherName}</td></tr>
                        <tr><td><strong>Passport/CNIC</strong></td><td>{child.CNIC}</td></tr>
                        <tr><td><strong>City</strong></td><td>{child.City}</td></tr>
                    </table>

                    <!-- Vaccine Table -->
                    <h3>Vaccines</h3>
                    <table>
                        <thead>
                            <tr>
                                <th>Vaccine</th>
                                <th>Status</th>
                                <th>Brand</th>
                                <th>Manufacturer</th>
                                <th>Route/Site</th>
                                <th>Batch/Lot</th>
                                <th>Date</th>
                                <th>Validity</th>
                            </tr>
                        </thead>
                        <tbody>
                            {vaccineRows}
                        </tbody>
                    </table>

                    <!-- Doctor Info -->
                    <p><strong>Physician/Doctor:</strong> {child.Clinic?.Doctor?.DisplayName} - {child.Clinic?.Doctor?.AdditionalInfo}</p>
                    <p><strong>Center:</strong> {child.Clinic?.Name} ({child.Clinic?.RegNo})</p>
                </div>
            </body>
            </html>";

            return new ContentResult
            {
                Content = htmlContent,
                ContentType = "text/html",
                StatusCode = 200
            };
        }

        [HttpGet("{id}/CustomVerify")]
        public IActionResult DownloadCustomPDF(int id, bool includeFuture = true)
        {
            Child dbScheduleChild;
            { dbScheduleChild = _db.Childs.Where(x => x.Id == id).FirstOrDefault(); }
            var stream = CreateCustomPdf(id, includeFuture);
            return File(stream, "application/pdf", CustomPdfFileName(dbScheduleChild, includeFuture));
        }

        [HttpGet("{id}/verification-Custom-PDF")]
        public IActionResult ViewCustomPDF(int id)
        {
            Child dbScheduleChild;
            { dbScheduleChild = _db.Childs.Where(x => x.Id == id).FirstOrDefault(); }
            var stream = CreateCustomPdf(id);
            var FileName = FileNamePart(dbScheduleChild.Name) + "_Schedule_" +
                           Pkt.NowWall().ToString("MMMM-dd-yyyy") + ".pdf";
            Response.Headers.Add("X-Frame-Options", "ALLOWALL");
            Response.Headers.Add("Content-Disposition", $"inline; filename={FileName}");
            return File(stream, "application/pdf");
        }

        [HttpGet("{id}/CustomLandscapeVerify")]
        public IActionResult DownloadCustomLandscapePDF(int id, bool includeFuture = true)
        {
            var dbScheduleChild = _db.Childs.Where(x => x.Id == id).FirstOrDefault();
            var output = CreateCustomLandscapePdf(id, includeFuture);
            if (output == null)
            {
                return null;
            }
            return File(output.ToArray(), "application/pdf", CustomPdfFileName(dbScheduleChild, includeFuture));
        }

        private Stream CreateCustomPdf(int childId, bool includeFuture = true)
        {
            var dbChild = _db.Childs
                                  .Include(x => x.User)
                                  .Include(x => x.Clinic)
                                  .ThenInclude(x => x.Doctor)
                                  .ThenInclude(x => x.User)
                                  .Where(x => x.Id == childId)
                                  .FirstOrDefault();
            if (dbChild == null) 
            {
                return null;
            }
            var dbDoctor = dbChild.Clinic?.Doctor;
            var child = _db.Childs
                                .Include(x => x.Schedules.Where(s => s.IsSkip != true)) // Exclude skipped schedules
                                .ThenInclude(x => x.Dose)
                                .Include(x => x.Schedules.Where(s => s.IsSkip != true))
                                .ThenInclude(x => x.Brand)
                                .FirstOrDefault(c => c.Id == childId);
            var dbSchedules = child.Schedules.ToList();
            // Optionally hide not-yet-administered ("future"/due) doses.
            if (!includeFuture)
                dbSchedules = dbSchedules.Where(s => s.IsDone == true && s.GivenDate.HasValue && s.GivenDate.Value != DateTime.MinValue).ToList();
            var Gender = 1;
            if (dbChild.Gender == "Girl") Gender = 2;
            foreach (var sch in dbSchedules)
            {
                if (sch.IsDone == true) sch.Date = sch.GivenDate ?? Pkt.NowWall();
            }
            dbSchedules = dbSchedules.OrderBy(x => x.Date).ToList();
            int count = 0;
            var document = new Document(PageSize.A4, 45, 45, 30, 30);
            {
                var output = new MemoryStream();
                var writer = PdfWriter.GetInstance(document, output);
                writer.CloseStream = false;
                writer.PageEvent = new PDFFooter(child);
                document.Open();
                // QR Code URL
                var baseUrl = "https://myapi.vaccinationcentre.com/api";
                var qrCodeUrl = VerifyQrUrl(dbDoctor, "vaccination", $"{baseUrl}/Child/{childId}/Download-Custom-PDF");
                try
                {
                    using (QRCodeGenerator qrGenerator = new QRCodeGenerator())
                    using (QRCodeData qrCodeData = qrGenerator.CreateQrCode(qrCodeUrl, QRCodeGenerator.ECCLevel.Q))
                    {
                        var qrCode = new BitmapByteQRCode(qrCodeData);
                        byte[] qrCodeImage = qrCode.GetGraphic(18);
                        if (qrCodeImage != null && qrCodeImage.Length > 0)
                        {
                            using (MemoryStream ms = new MemoryStream(qrCodeImage))
                            {
                                var pdfQrCode = VectorQrImage(writer, qrCodeData, 60f);
                                pdfQrCode.ScaleAbsolute(60f, 60f);
                                float marginLeft = document.PageSize.Width / 2 - pdfQrCode.ScaledWidth / 2;
                                float qrCodeXPosition = marginLeft;
                                float marginTop = 0f - 4f;
                                float qrCodeYPosition = document.PageSize.Height - 100f - marginTop;
                                pdfQrCode.SetAbsolutePosition(qrCodeXPosition, qrCodeYPosition);
                                writer.DirectContent.AddImage(pdfQrCode);
                            }
                        }
                        else
                        {
                            Console.WriteLine($"Warning: QR code image for child ID {childId} was null or empty.");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error generating QR code: {ex.Message}");
                }
                PdfPTable upperTable = new PdfPTable(3);
                float[] upperTableWidths = new float[] { 230f, 75f, 230f };
                upperTable.HorizontalAlignment = 0;
                upperTable.TotalWidth = 510f;
                upperTable.LockedWidth = true;
                upperTable.SetWidths(upperTableWidths);
                upperTable.AddCell(CreateCell(dbDoctor?.DisplayName ?? "", "bold", 2, "left", "description"));
                var imgPath = dbChild.Clinic?.MonogramImage != null ? Path.Combine(_host.ContentRootPath, dbChild.Clinic.MonogramImage) : null;
                // Handle clinic logo
                var logoPath = dbChild.Clinic?.MonogramImage != null ?
                    Path.Combine(_host.ContentRootPath, dbChild.Clinic.MonogramImage) : null;
                PdfPCell imageCell = new PdfPCell(new Phrase(""))
                {
                    Colspan = 1,
                    Rowspan = 2,
                    Border = 0,
                    FixedHeight = 50f,
                    HorizontalAlignment = Element.ALIGN_RIGHT
                };
                if (logoPath != null && System.IO.File.Exists(logoPath))
                {
                    var img = LoadHeaderLogo(writer, logoPath);
                    img.ScaleAbsolute(160f, 50f);
                    imageCell = new PdfPCell(img, false)
                    {
                        Colspan = 1,
                        Rowspan = 2,
                        Border = 0,
                        FixedHeight = 50f,
                        HorizontalAlignment = Element.ALIGN_RIGHT
                    };
                }
                upperTable.AddCell(imageCell);
                upperTable.AddCell(CreateCell(dbDoctor?.AdditionalInfo ?? "", "unbold", 2, "left", "description"));
                upperTable.AddCell(CreateCell("", "", 2, "right", "description"));
                upperTable.AddCell(CreateCell("", "unbold", 2, "left", "description"));
                upperTable.AddCell(CreateCell("", "", 2, "right", "description"));
                upperTable.AddCell(CreateCell("", "unbold", 2, "left", "description"));
                upperTable.AddCell(CreateCell("", "", 2, "right", "description"));
                string patientName = child.Name;
                string relation = child.FatherName;
                DateTime dob = child.DOB;
                string passport = child.CNIC;
                string city = child.City;
                string Nationality = child.Nationality;
                string mrNumber = child.City;
                string clinicName = child.Clinic.Name;
                string doctorDetails = child.Clinic.Doctor.DisplayName;
                string additionalInfo = child.Clinic.Doctor.AdditionalInfo;
                string clinicAddress = child.Clinic.Address;
                string clinicPhoneNumber = child.Clinic.PhoneNumber;
                string userPhoneNumber = "+" + dbChild.User.CountryCode + "-" + dbChild.User.MobileNumber;
                string userEmail = child.Email;
                string cnic= child.CNIC;
                document.Add(upperTable);
                Font greenFont = FontFactory.GetFont(FontFactory.HELVETICA_BOLD, 11,new BaseColor(0, 100, 0));
                Paragraph title = new Paragraph($"IMMUNIZATION RECORD (MR No: {MrNumber(childId)})", greenFont);
                title.Alignment = Element.ALIGN_CENTER;
                document.Add(title);
                var patientTable = new PdfPTable(4) { WidthPercentage = 100 };
                patientTable.SetWidths(new float[] { 2, 2, 2, 2 });
                patientTable.DefaultCell.BorderColor = new BaseColor(159, 226, 191);
                patientTable.DefaultCell.BorderWidth = 0.5f;
                var cellFontBold = FontFactory.GetFont(FontFactory.HELVETICA_BOLD, 10);
                var cellFontNormal = FontFactory.GetFont(FontFactory.HELVETICA, 10);
                patientTable.AddCell(CreateCell1("Name:", cellFontBold, new BaseColor(159, 226, 191)));
                patientTable.AddCell(CreateCell1(patientName, cellFontNormal, BaseColor.White));
                patientTable.AddCell(CreateCell1("S/D/W/o:", cellFontBold, new BaseColor(159, 226, 191)));
                patientTable.AddCell(CreateCell1(relation, cellFontNormal, BaseColor.White));
                patientTable.AddCell(CreateCell1("Date of Birth:", cellFontBold, new BaseColor(159, 226, 191)));
                patientTable.AddCell(CreateCell1(dob.ToString("dd/MM/yyyy"), cellFontNormal, BaseColor.White));
                patientTable.AddCell(CreateCell1("Phone No:", cellFontBold, new BaseColor(159, 226, 191)));
                patientTable.AddCell(CreateCell1(userPhoneNumber, cellFontNormal, BaseColor.White));
                
                // Third row: Passport or CNIC (if available) and City (if available)
                if(cnic!=null && cnic != "")
                {
                    patientTable.AddCell(CreateCell1("Passport / CNIC:", cellFontBold, new BaseColor(159, 226, 191)));
                    patientTable.AddCell(CreateCell1(cnic, cellFontNormal, BaseColor.White));
                    
                    // Add city on same row if available, otherwise add empty cells
                    if(city != null && city != "")
                    {
                        patientTable.AddCell(CreateCell1("City:", cellFontBold, new BaseColor(159, 226, 191)));
                        patientTable.AddCell(CreateCell1(city, cellFontNormal, BaseColor.White));
                    }
                    else
                    {
                        patientTable.AddCell(CreateCell1("", cellFontNormal, BaseColor.White));
                        patientTable.AddCell(CreateCell1("", cellFontNormal, BaseColor.White));
                    }
                }
                else if(city != null && city != "")
                {
                    // If no CNIC/Passport but city exists, show city on third row
                    patientTable.AddCell(CreateCell1("City:", cellFontBold, new BaseColor(159, 226, 191)));
                    patientTable.AddCell(CreateCell1(city, cellFontNormal, BaseColor.White));
                    patientTable.AddCell(CreateCell1("", cellFontNormal, BaseColor.White));
                    patientTable.AddCell(CreateCell1("", cellFontNormal, BaseColor.White));
                }
                else{}
                document.Add(new Paragraph(" ", FontFactory.GetFont(FontFactory.HELVETICA, 10)) { SpacingBefore = -10f });
                document.Add(patientTable);
                PdfPCell CreateCell1(string text, Font font, BaseColor backgroundColor)
                {
                    var cell = new PdfPCell(new Phrase(text, font))
                    {
                        BackgroundColor = backgroundColor,
                        BorderColor = BaseColor.Gray,
                        BorderWidth = 1f
                    };
                    return cell;
                }
                float[] widths = new float[] { 20f, 145f, 50f, 70, 70f, 60f, 60f, 60f };
                PdfPTable table = new PdfPTable(8);
                table.HorizontalAlignment = 0;
                table.TotalWidth = 510f;
                table.LockedWidth = true;
                table.SpacingBefore = 5;
                table.SetWidths(widths);
                BaseColor lightGreen = new BaseColor(144, 238, 144);
                table.AddCell(CreateCell("Sr", "LightGreen", 1, "center", "scheduleRecords"));
                table.AddCell(CreateCell("Vaccine", "LightGreen", 1, "center", "scheduleRecords"));
                table.AddCell(CreateCell("Status", "LightGreen", 1, "center", "scheduleRecords"));
                table.AddCell(CreateCell("Date", "LightGreen", 1, "center", "scheduleRecords"));
                table.AddCell(CreateCell("Brand", "LightGreen", 1, "center", "scheduleRecords"));
                table.AddCell(CreateCell("Weight", "LightGreen", 1, "center", "scheduleRecords"));
                table.AddCell(CreateCell("Height", "LightGreen", 1, "center", "scheduleRecords"));
                table.AddCell(CreateCell("OFC/BMI", "LightGreen", 1, "center", "scheduleRecords"));
                foreach (var dbSchedule in dbSchedules)
                {
                    if (dbSchedule.IsSkip != true
                    //  && !dbSchedule.Dose.Name.StartsWith("Flu") &&
                    //     !dbSchedule.Dose.Name.StartsWith("Typhoid")
                        )
                    {
                        int doseCount = 0;
                        Paragraph p = new Paragraph();
                        count++;
                        doseCount++;
                        Font font = FontFactory.GetFont(FontFactory.HELVETICA, 10);
                        Font rangevaluefont = FontFactory.GetFont(FontFactory.HELVETICA, 8);
                        Font rangefont = FontFactory.GetFont(FontFactory.HELVETICA, 6);
                        Font boldfont = FontFactory.GetFont(FontFactory.HELVETICA, 10, Font.BOLD);
                        Font boldfont1 = FontFactory.GetFont(FontFactory.HELVETICA, 10, Font.BOLD, new BaseColor(0, 128, 0));
                        Font italicfont = FontFactory.GetFont(FontFactory.HELVETICA, 10, Font.ITALIC);
                        Font italicfont1 = FontFactory.GetFont(FontFactory.HELVETICA, 10, Font.ITALIC, new BaseColor(255, 0, 0));
                        {
                            PdfPCell ageCell = new PdfPCell(new Phrase(count.ToString(), font));
                            ageCell.HorizontalAlignment = Element.ALIGN_CENTER;
                            ageCell.FixedHeight = 15f;
                            ageCell.BorderColor = GrayColor.LightGray;
                            table.AddCell(ageCell);
                            PdfPCell dosenameCell = new PdfPCell(new Phrase(System.Text.RegularExpressions.Regex.Replace(dbSchedule.Dose.Name, @"\s+\d+$", ""), font));
                            dosenameCell.HorizontalAlignment = Element.ALIGN_LEFT;
                            dosenameCell.BorderColor = GrayColor.LightGray;
                            table.AddCell(dosenameCell);
                            if (dbSchedule.IsDone == true && dbSchedule.IsDisease != true && dbSchedule.Due2EPI != true)
                            {
                                PdfPCell statusCell = new PdfPCell(new Phrase("Given", boldfont1));
                                statusCell.HorizontalAlignment = Element.ALIGN_LEFT;
                                statusCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(statusCell);
                            }
                            else if (dbSchedule.IsDone == true && dbSchedule.IsDisease != true && dbSchedule.Due2EPI == true)
                            {
                                PdfPCell statusCell = new PdfPCell(new Phrase("By EPI", font));
                                statusCell.HorizontalAlignment = Element.ALIGN_LEFT;
                                statusCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(statusCell);
                            }
                            else if (dbSchedule.IsDone == false && dbSchedule.IsDisease != true &&
                                        !checkForMissed(dbSchedule.Date))
                            {
                                PdfPCell statusCell = new PdfPCell(new Phrase("Due", font));
                                statusCell.HorizontalAlignment = Element.ALIGN_LEFT;
                                statusCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(statusCell);
                            }
                            else if (dbSchedule.IsDone == false && dbSchedule.IsDisease != true &&
                                        checkForMissed(dbSchedule.Date))
                            {
                                PdfPCell statusCell = new PdfPCell(new Phrase("Missed", italicfont1));
                                statusCell.HorizontalAlignment = Element.ALIGN_RIGHT;
                                statusCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(statusCell);
                            }
                            else
                            {
                                PdfPCell statusCell = new PdfPCell(new Phrase("Disease", font));
                                statusCell.HorizontalAlignment = Element.ALIGN_LEFT;
                                statusCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(statusCell);
                            }
                            if (dbSchedule.IsDone == true && dbSchedule.IsDisease != true && dbSchedule.Due2EPI != true)
                            {
                                PdfPCell dateCell = new PdfPCell(new Phrase(dbSchedule.GivenDate?.Date.ToString("dd/MM/yyyy"), font));
                                dateCell.HorizontalAlignment = Element.ALIGN_CENTER;
                                dateCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(dateCell);
                            }
                            else if (dbSchedule.IsDisease == true)
                            {
                                PdfPCell dateCell = new PdfPCell(new Phrase(DiseaseYearLabel(dbSchedule) + " Y", font));
                                dateCell.HorizontalAlignment = Element.ALIGN_CENTER;
                                dateCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(dateCell);
                            }
                            else
                            {
                                PdfPCell dateCell = new PdfPCell(new Phrase(dbSchedule.Date.Date.ToString("dd/MM/yyyy"), font));
                                dateCell.HorizontalAlignment = Element.ALIGN_CENTER;
                                dateCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(dateCell);
                            }
                            string brandName = " ";
                            if (dbSchedule.BrandId != null && dbSchedule.IsDone != false)
                            {
                                brandName = dbSchedule.Brand.Name.ToString();
                            }
                            else if (dbSchedule.BrandId == null && dbSchedule.IsDone != false && dbSchedule.IsDisease != true)
                            {
                                brandName = "OHF*";
                            }
                            Font brandFont = FontFactory.GetFont(FontFactory.HELVETICA, ShrinkToFit(brandName, 10f, 46f));
                            PdfPCell brandCell = new PdfPCell(new Phrase(brandName, brandFont));
                            brandCell.HorizontalAlignment = Element.ALIGN_LEFT;
                            brandCell.BorderColor = GrayColor.LightGray;
                            brandCell.NoWrap = true;
                            table.AddCell(brandCell);
                            if (dbSchedule.IsDone == true && dbSchedule.IsDisease != true && dbSchedule.Due2EPI != true)
                            {
                                DateTime currentDate = Pkt.NowWall();
                                var ageInMonths = Convert.ToInt32((dbSchedule.GivenDate?.Date.Year - dbChild.DOB.Date.Year) * 12 +
                                                                    dbSchedule.GivenDate?.Date.Month - dbChild.DOB.Date.Month +
                                                                    (dbSchedule.GivenDate?.Day >= dbChild.DOB.Date.Day ? 0
                                                                    : -1));
                                NormalRange normalrange =
                                    _db.NormalRanges.Where(x => x.Age == ageInMonths && x.Gender == Gender).FirstOrDefault();
                                Paragraph pw = new Paragraph("", rangevaluefont);
                                if (dbSchedule.Weight > 0)
                                {
                                    pw.Add(new Chunk(dbSchedule.Weight.ToString(), rangevaluefont));
                                    if (normalrange != null) pw.Add(new Chunk(" (" + normalrange.WeightMin + "-" + normalrange.WeightMax + ")", rangefont));
                                }
                                PdfPCell weightCell = new PdfPCell(pw);
                                weightCell.HorizontalAlignment = Element.ALIGN_CENTER;
                                weightCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(weightCell);
                                Paragraph ph = new Paragraph("", rangevaluefont);
                                if (dbSchedule.Height > 0)
                                {
                                    ph.Add(new Chunk(dbSchedule.Height.ToString(), rangevaluefont));
                                    if (normalrange != null) ph.Add(new Chunk(" (" + normalrange.HeightMin + "-" + normalrange.HeightMax + ")", rangefont));
                                }
                                PdfPCell heightCell = new PdfPCell(ph);
                                heightCell.HorizontalAlignment = Element.ALIGN_CENTER;
                                heightCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(heightCell);
                                Paragraph pc = new Paragraph("", rangevaluefont);
                                if (dbSchedule.Circle > 0 && ageInMonths < 25)
                                {
                                    pc.Add(new Chunk(dbSchedule.Circle.ToString(), rangevaluefont));
                                    if (normalrange != null) pc.Add(new Chunk(" (" + normalrange.OfcMin + "-" + normalrange.OfcMax + ")", rangefont));
                                }
                                // FOR BMI
                                if (dbSchedule.Height > 0 && dbSchedule.Weight > 0 && ageInMonths > 24)
                                {
                                    double BMI = (double)(dbSchedule.Weight / (dbSchedule.Height * dbSchedule.Height / 10000));
                                    BMI = Math.Round(BMI, 1);
                                    pc.Add(new Chunk(BMI.ToString(), rangevaluefont));
                                    if (normalrange != null) pc.Add(new Chunk(" (" + normalrange.OfcMin + "-" + normalrange.OfcMax + ")", rangefont));
                                }
                                PdfPCell circleCell = new PdfPCell(pc);
                                circleCell.HorizontalAlignment = Element.ALIGN_CENTER;
                                circleCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(circleCell);
                            }
                            else
                            {
                                PdfPCell weightCell = new PdfPCell(new Phrase("", font));
                                weightCell.HorizontalAlignment = Element.ALIGN_CENTER;
                                weightCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(weightCell);
                                PdfPCell heightCell = new PdfPCell(new Phrase("", font));
                                heightCell.HorizontalAlignment = Element.ALIGN_CENTER;
                                heightCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(heightCell);
                                PdfPCell circleCell = new PdfPCell(new Phrase("", font));
                                circleCell.HorizontalAlignment = Element.ALIGN_CENTER;
                                circleCell.BorderColor = GrayColor.LightGray;
                                table.AddCell(circleCell);
                            }
                        }
                    }
                }
                document.Add(table);
                document.Close();
                output.Seek(0, SeekOrigin.Begin);
                return output;
            }
        }

        [Owns(OwnerKind.Child, "Id")]
        [HttpGet("{Id}/Download-Custom-PDF")]
        public IActionResult GenerateVerifyCustomPdf(int Id)
        {
            var fileUrl = $"https://myapi.vaccinationcentre.com/api/Child/{Id}/verification-Custom-PDF";

            string htmlContent = $@"
                                    <!DOCTYPE html>
                                    <html lang='en'>
                                    <head>
                                        <meta charset='UTF-8'>
                                        <meta name='viewport' content='width=device-width, initial-scale=1.0'>
                                        <title>QR Code Viewer</title>
                                    </head>
                                    <body style='font-family: Arial, sans-serif; text-align: center; padding: 20px;'>
                                        <h1>Immunization Record</h1>
                                        <p><a href='{fileUrl}' target='_blank'>click here</a> to view the details.</p>
                                        <iframe src='{fileUrl}' width='600' height='700' style='border: 1px solid #ccc;'></iframe>
                                    </body>
                                    </html>";

            return new ContentResult
            {
                Content = htmlContent,
                ContentType = "text/html",
                StatusCode = 200
            };
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [HttpGet("check-for-missed")]
        public bool checkForMissed(DateTime DueDate)
        {
            // By calendar day: a dose due today is still Due, it only becomes Missed tomorrow.
            return Pkt.NowWall().Date > DueDate.Date;
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [HttpGet("{keyword}/search")]
        public Response<IEnumerable<ChildDTO>> SearchChildren(string keyword)
        {
            {
                List<Child> dbChildrenResults = new List<Child>();
                List<ChildDTO> childDTOs = new List<ChildDTO>();

                dbChildrenResults = _db.Childs
                                        .Include(x => x.User)
                                        .Where(c => c.Name.ToLower().Contains(keyword.ToLower()) ||
                                                    c.FatherName.ToLower().Contains(keyword.ToLower()))
                                        .ToList();
                childDTOs.AddRange(_mapper.Map<List<ChildDTO>>(dbChildrenResults));

                foreach (var item in childDTOs)
                {
                    var match = dbChildrenResults.Where(x => x.Id == item.Id).FirstOrDefault();
                    item.MobileNumber = match?.User?.MobileNumber;
                }

                return new Response<IEnumerable<ChildDTO>>(true, null, childDTOs);
            }
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [HttpGet("search")]
        public Response<IEnumerable<ChildDTO>> SearchChildrenByCity(
            [FromQuery] string name = "", [FromQuery] string city = "", [FromQuery] string fromdob = "",
            [FromQuery] string todob = "", [FromQuery] string gender = "", [FromQuery] string vaccineid = "",
            [FromQuery] string doctorid = "")
        {
            List<Child> dbChildrenResults = new List<Child>();

            // if (!String.IsNullOrEmpty (vaccineid) && !String.IsNullOrEmpty (doctorid))
            // {
            //     var dose = _db.Doses.Where(x => x.VaccineId == Convert.ToInt32(vaccineid)).FirstOrDefault();
            //     if (dose != null ) {
            //     schedules = _db.Schedules.Where(x=>x.DoseId == dose.Id).Include(x => x.Child).ToList();
            //     dbChildrenResults = schedules.Select(x=>x.Child).ToList ();
            //     }
            // }
            // List<Child> dbChildrenResults = _db.Childs.Include (x => x.User).ToList ();
            List<ChildDTO> childDTOs = new List<ChildDTO>();
            List<Schedule> schedules = new List<Schedule>();
            List<Clinic> clinics = new List<Clinic>();
            Dose dose = new Dose();
            Doctor doctor = new Doctor();
            if (!String.IsNullOrEmpty(name))
                dbChildrenResults = dbChildrenResults
                                        .Where(c => c.Name.ToLower().Contains(name.Trim().ToLower()) ||
                                                    c.FatherName.ToLower().Contains(name.Trim().ToLower()))
                                        .ToList();

            if (!String.IsNullOrEmpty(city))
                dbChildrenResults =
                    dbChildrenResults.Where(c => c.City != null && c.City.ToLower().Contains(city.Trim().ToLower())).ToList();

            if (!String.IsNullOrEmpty(fromdob) && !String.IsNullOrEmpty(todob))
                dbChildrenResults =
                    dbChildrenResults
                        .Where(c => c.DOB >= Convert.ToDateTime(fromdob).Date && c.DOB <= Convert.ToDateTime(todob).Date)
                        .ToList();

            if (!String.IsNullOrEmpty(gender)) dbChildrenResults = dbChildrenResults.Where(c => c.Gender == gender).ToList();

            if (!String.IsNullOrEmpty(vaccineid))
            {
                // dose = _db.Doses.Where(x => x.VaccineId == Convert.ToInt32(vaccineid)).FirstOrDefault();
                // if (dose != null ) {
                // schedules = _db.Schedules.Where(x=>x.DoseId == dose.Id).Include(x => x.Child).ToList();
                // dbChildrenResults = schedules.Select(x=>x.Child).ToList ();
                // }
            }

            if (!String.IsNullOrEmpty(doctorid))
            {
                doctor = _db.Doctors.Where(x => x.Id == Convert.ToInt32(doctorid)).Include(x => x.Clinics).FirstOrDefault();
                clinics = doctor.Clinics.ToList();
                foreach (var clinic in clinics)
                {
                    dbChildrenResults = dbChildrenResults.Where(c => c.ClinicId == clinic.Id).ToList();
                }
            }

            childDTOs.AddRange(_mapper.Map<List<ChildDTO>>(dbChildrenResults));

            foreach (var item in childDTOs)
            {
                var match = dbChildrenResults.Where(x => x.Id == item.Id).FirstOrDefault();
                item.MobileNumber = match?.User?.MobileNumber;
            }

            return new Response<IEnumerable<ChildDTO>>(true, null, childDTOs);
        }

        [Owns(OwnerKind.Clinic, "ClinicId")]
        [HttpPost]
        public Response<ChildDTO> Post(ChildDTO childDTO)
        {
            var phoneErr = PhoneRules.Check(childDTO.CountryCode, childDTO.MobileNumber, out var phoneNorm);
            if (phoneErr != null) return new Response<ChildDTO>(false, phoneErr, null);
            childDTO.MobileNumber = phoneNorm;
            TextInfo textInfo = new CultureInfo("en-US", false).TextInfo;
            childDTO.Name = textInfo.ToTitleCase(childDTO.Name);
            childDTO.FatherName = textInfo.ToTitleCase(childDTO.FatherName);
            {
                Child childDB = _mapper.Map<Child>(childDTO);
                childDB.AddedByPaId = childDTO.AddedByPaId;
                childDB.IsPAApprove = childDTO.AddedByPaId == null ? true : childDTO.IsPAApprove;
                childDB.CreatedAt = DateTime.UtcNow;
                User user = _db.Users.Where(x => x.MobileNumber == childDTO.MobileNumber && x.UserType == "PARENT").FirstOrDefault();
                if (user == null)
                {
                    User userDB = new User();
                    userDB.MobileNumber = childDTO.MobileNumber;
                    userDB.Password = childDTO.Password;
                    userDB.CountryCode = childDTO.CountryCode;
                    userDB.UserType = "PARENT";
                    _db.Users.Add(userDB);
                    _db.SaveChanges();
                    childDB.UserId = userDB.Id;
                    _db.Childs.Add(childDB);
                    _db.SaveChanges();
                }
                else
                {
                    childDTO.Password = user.Password;
                    // Duplicate = same child name under the same parent number. DOB is deliberately
                    // NOT part of the match (a mistyped DOB would let a duplicate through); it is
                    // shown in the message so staff can confirm it's the same child.
                    var sameNameChildren = _db.Childs
                        .Where(x => x.Name.Equals(childDTO.Name) && x.UserId == user.Id)
                        .Select(x => new { x.ClinicId, x.DOB })
                        .ToList();
                    if (sameNameChildren.Count > 0)
                    {
                        long newDoctorId = _db.Clinics.Where(c => c.Id == childDTO.ClinicId)
                            .Select(c => c.DoctorId).FirstOrDefault();
                        var myClinicIds = _db.Clinics.Where(c => c.DoctorId == newDoctorId)
                            .Select(c => c.Id).ToList();
                        var mine = sameNameChildren.FirstOrDefault(x => myClinicIds.Contains(x.ClinicId));
                        if (mine != null)
                            return new Response<ChildDTO>(
                                false,
                                "This child is already your patient (" + childDTO.Name + ", DOB " + mine.DOB.ToString("dd-MM-yyyy") +
                                "). Search for them in your patient list instead of adding again.",
                                null);
                        var other = sameNameChildren[0];
                        return new Response<ChildDTO>(
                            false,
                            "A child named " + childDTO.Name + " (DOB " + other.DOB.ToString("dd-MM-yyyy") +
                            ") is already registered on this number with another doctor. Parent should login and start change doctor process.",
                            null);
                    }
                    childDB.UserId = user.Id;
                    _db.Childs.Add(childDB);
                    _db.SaveChanges();
                }
                childDTO.Id = childDB.Id;
                if (childDTO.Type == "regular")
                {
                    Clinic clinic = _db.Clinics.Where(x => x.Id == childDTO.ClinicId).Include(x => x.Doctor).FirstOrDefault();
                    Doctor doctor = clinic.Doctor;

                    // EPI Plus: insert the child's real government-EPI history (batched, single
                    // SaveChanges, wrapped in try/catch) BEFORE the doctor's own clinic-template
                    // loop below — that loop's MinGap floor reads these rows once persisted.
                    if (childDTO.IsEPIDone)
                    {
                        try
                        {
                            InsertEpiHistoryDoses(childDTO);
                            InsertEpiClinicTopUps(childDTO);
                            _db.SaveChanges();
                        }
                        catch (Exception e)
                        {
                            Console.WriteLine("EPI Plus history insert failed: " + e);
                            // A failed SaveChanges leaves the just-added Schedule entities tracked
                            // as "Added" — the very next SaveChanges call (in the clinic loop below)
                            // would retry the same failing inserts and throw again, uncaught, killing
                            // the whole registration with zero schedule rows saved at all. Detach them
                            // so the clinic loop below can proceed independently of this failure.
                            foreach (var entry in _db.ChangeTracker.Entries<Schedule>().ToList())
                            {
                                if (entry.State == EntityState.Added)
                                    entry.State = EntityState.Detached;
                            }
                        }
                    }

                    // EPI Plus children get their entire schedule from InsertEpiHistoryDoses +
                    // InsertEpiClinicTopUps above — that pair is the complete, guaranteed dose set
                    // per the approved spec. The doctor's own generic DoctorSchedules template below
                    // is for regular (non-EPI) registrations only: running it for an EPI Plus child
                    // would silently layer in whatever else the doctor's template happens to contain
                    // (e.g. PPSV/PCV, DTaP) that was never part of the EPI Plus rule set, and — since
                    // its "already exists" check is DoseId-only — anything not already inserted by
                    // the EPI methods sails straight through at the template's own generic date.
                    List<DoctorSchedule> dss = childDTO.IsEPIDone
                        ? new List<DoctorSchedule>()
                        : _db.DoctorSchedules.Where(x => x.DoctorId == doctor.Id)
                            .Include(x => x.Dose).ToList()
                            .OrderBy(x => x.Dose.VaccineId).ThenBy(x => x.Dose.DoseOrder ?? 0).ToList();
                    foreach (DoctorSchedule ds in dss)
                    {
                        var dbDose = _db.Doses.Where(x => x.Id == ds.DoseId).Include(x => x.Vaccine).FirstOrDefault();
                        {
                            Schedule cvd = new Schedule();
                            cvd.ChildId = childDTO.Id;
                            cvd.DoseId = ds.DoseId;
                            if (childDTO.Gender == "Boy" && ds.Dose.Name.StartsWith("HPV"))
                                continue;

                            // Only an explicit "off" (false) is skipped. A NULL IsActive
                            // (legacy rows saved before the frontend sent the flag) counts as
                            // active — matching how the schedule page displays them as checked.
                            if (childDTO.IsSkip == true && ds.IsActive == false)
                                continue;

                            if (ds.Dose.Name.StartsWith("HPV") && ds.Dose.DoseOrder == 3) cvd.IsSkip = true;
                            cvd.Date = calculateDate(childDTO.DOB, ds.GapInDays);
                            // Min-age floor (SCHEDULE_MINAGE_FLOOR_SPEC.md): a template date below the
                            // dose's minimum age is lifted to DOB + MinAge. The template is not changed.
                            if (dbDose != null)
                                cvd.Date = VaccineAPI.Services.MinAgeFloor.ForRegistration(_db, childDTO.Id,
                                    childDTO.Type, childDTO.DOB, dbDose, cvd.Date);

                            // MinGap floor at registration: a later dose of a vaccine may not be
                            // due before (previous dose's due date + MinGap). Take the later of the
                            // age-based date and the gap-based date. Purely additive — never pulls a
                            // date earlier, and doses with no MinGap / DoseOrder 1 are unaffected.
                            if (dbDose != null && dbDose.MinGap.HasValue && (dbDose.DoseOrder ?? 0) > 1)
                            {
                                var prevDose = _db.Doses.FirstOrDefault(x =>
                                    x.VaccineId == dbDose.VaccineId && x.DoseOrder == (dbDose.DoseOrder - 1));
                                if (prevDose != null)
                                {
                                    var prevSchedule = _db.Schedules.FirstOrDefault(x =>
                                        x.ChildId == childDTO.Id && x.DoseId == prevDose.Id);
                                    if (prevSchedule != null)
                                    {
                                        var gapDate = calculateDate(prevSchedule.Date, dbDose.MinGap.Value);
                                        if (gapDate > cvd.Date)
                                            cvd.Date = gapDate;
                                    }
                                }
                            }
                            cvd.DiseaseYear = "";
                            bool alreadyExists = _db.Schedules.Any(x =>
                                x.ChildId == cvd.ChildId && x.DoseId == cvd.DoseId);
                            if (!alreadyExists)
                            {
                                _db.Schedules.Add(cvd);
                                _db.SaveChanges();
                            }
                        }
                    }
                    _db.SaveChanges();
                }
                // AsNoTracking() is required here: childDB (added above) is still tracked by
                // this request's DbContext, so a tracked re-query would return that same
                // instance via EF's identity map — with Clinic/User left null, since
                // AutoMapperProfile.Ignore()s them on Child<-ChildDTO — instead of actually
                // reloading the Includes below. That was the root cause of registration
                // emails silently failing: ParentEmail dereferences Clinic/User with no
                // null guards, threw a NullReferenceException, and was swallowed below.
                Child c = _db.Childs.AsNoTracking().Where(x => x.Id == childDTO.Id)
                              .Include(x => x.User)
                              .Include(x => x.Clinic)
                                  .ThenInclude(cl => cl.Doctor)
                                      .ThenInclude(d => d.User)
                              .FirstOrDefault();
                // TEMP DIAGNOSTIC 2026-08-28: surfacing the exact failure to confirm the fix.
                // Remove once verified.
                string emailDebugMessage = null;
                try
                {
                    if (c == null)
                        emailDebugMessage = "EMAIL_DEBUG: reload query returned null Child";
                    else if (c.Email != "")
                    {
                        var linkToken = LinkLoginToken.Generate(c.UserId, c.Id, LinkLoginSecret());
                        emailDebugMessage = UserEmail.ParentEmail(c, linkToken, _host.ContentRootPath, _db) is string err
                            ? "EMAIL_DEBUG: " + err
                            : null;
                    }
                    else
                        emailDebugMessage = "EMAIL_DEBUG: c.Email was empty/null (value=\"" + c.Email + "\")";
                }
                catch (Exception e)
                {
                    Console.WriteLine("Registration email failed: " + e);
                    emailDebugMessage = "EMAIL_DEBUG: " + e.GetType().Name + ": " + e.Message
                        + " | StackTrace: " + e.StackTrace;
                }
                childDTO.RecordUrl = c != null && AuthContext.Current != null
                    ? LinkLoginToken.ChildPageUrl("vaccine", c.Id, LinkLoginToken.Generate(c.UserId, c.Id, LinkLoginSecret()))
                    : null;
                return new Response<ChildDTO>(true, emailDebugMessage, childDTO);
            }
        }

        // POST: api/Child/agent-register — patient self-registration from VacAgent.
        // Thin wrapper around Post() above: validates the agent is allowed to register this
        // patient type (server-side, never trusting the client toggle), stamps AddedByAgentId
        // and AgentId (the agent both submitted and is the referral source), then reuses the
        // exact same registration logic (parent-user creation, EPI history, clinic-template
        // scheduling, etc.) as the doctor/PA/manager form. Auto-approved like a doctor/manager
        // registration — no IsPAApprove gate — only a doctor notification, same pattern as
        // BookingController's new-booking notification.
        [HttpPost("agent-register")]
        public Response<ChildDTO> PostAgentChild(ChildDTO childDTO)
        {
            var phoneErr = PhoneRules.Check(childDTO.CountryCode, childDTO.MobileNumber, out var phoneNorm);
            if (phoneErr != null) return new Response<ChildDTO>(false, phoneErr, null);
            childDTO.MobileNumber = phoneNorm;
            if (!childDTO.AgentId.HasValue)
                return new Response<ChildDTO>(false, "AgentId is required.", null);

            var agent = _db.Agents.FirstOrDefault(a => a.Id == childDTO.AgentId.Value);
            if (agent == null)
                return new Response<ChildDTO>(false, "Agent not found.", null);

            bool allowed = childDTO.Type switch
            {
                "regular" => agent.CanRegisterRegular,
                "special" => agent.CanRegisterCustomize,
                "travel" => agent.CanRegisterTravel,
                _ => false
            };
            // EPI Plus submits Type="regular" + IsEPIDone=true (same convention the doctor/PA
            // form uses — see add.page.ts's moveNextStep translation) so it needs its own check.
            if (childDTO.Type == "regular" && childDTO.IsEPIDone)
                allowed = agent.CanRegisterEPI;

            if (!allowed)
                return new Response<ChildDTO>(false, "This agent is not permitted to register this patient type.", null);

            // Regular/EPI Plus registration schedules the doctor's clinic-template doses at
            // submit time (see Post() below) and needs a real ClinicId to look up that doctor —
            // VacAgent's simplified form has no clinic picker, so this only works when the agent
            // has an assigned default clinic. Travel/Customize don't touch clinic scheduling.
            if ((childDTO.Type == "regular") && childDTO.ClinicId <= 0)
                return new Response<ChildDTO>(false, "This agent has no assigned clinic — ask the doctor to set one before registering Regular or EPI Plus patients.", null);

            // This route is public. Post() attaches the child to an existing parent account, echoes that
            // account's password back and emails a sign-in link to the address in the request, so a
            // number that already has an account must be added by clinic staff instead.
            if (_db.Users.Any(x => x.MobileNumber == childDTO.MobileNumber && x.UserType == "PARENT"))
                return new Response<ChildDTO>(false, "This number already has an account. Please ask the clinic to add the child.", null);

            childDTO.AddedByAgentId = agent.Id;
            childDTO.AgentId = agent.Id;

            var result = Post(childDTO);
            // An agent must never receive the parent's sign-in link.
            if (result.ResponseData != null) result.ResponseData.RecordUrl = null;

            if (result.IsSuccess)
            {
                try
                {
                    var clinic = _db.Clinics.Include(x => x.Doctor).FirstOrDefault(x => x.Id == childDTO.ClinicId);
                    var doctor = clinic?.Doctor;
                    if (doctor != null)
                    {
                        var title = "New Patient from Agent";
                        var message = agent.Name + " registered " + childDTO.Name + " (" +
                            (childDTO.Type == "travel" ? "Travel" : childDTO.Type == "special" ? "Customize" : childDTO.IsEPIDone ? "EPI Plus" : "Regular") +
                            ") at " + (clinic?.Name ?? "your clinic") + ". Review and plan vaccines.";

                        _db.Notifications.Add(new Notification
                        {
                            Type = "AgentRegisteredPatient",
                            RecipientType = "DOCTOR",
                            RecipientId = doctor.Id,
                            ChildId = result.ResponseData?.Id,
                            ClinicId = childDTO.ClinicId,
                            Title = title,
                            Message = message,
                            IsRead = false,
                            CreatedAt = DateTime.UtcNow
                        });
                        _db.SaveChanges();
                    }
                }
                catch (Exception e)
                {
                    // Notification failure must never fail the registration itself — the patient
                    // is already saved by this point.
                    Console.WriteLine("Agent-registration notification failed: " + e);
                }
            }

            return result;
        }

        [Owns(OwnerKind.Child, "ChildId")]
        [HttpPost("followup")]
        public Response<List<FollowUpDTO>> GetFollowUp(FollowUpDTO followUpDto)
        {
            try
            {
                if (followUpDto.DoctorId < 1)
                {
                    var dbChild = _db.Childs.Include("Clinic")
                                             .FirstOrDefault(c => c.Id == followUpDto.ChildId);
                    if (dbChild?.Clinic == null)
                    {
                        return new Response<List<FollowUpDTO>>(false, "Child or clinic not found.", null);
                    }
                    followUpDto.DoctorId = dbChild.Clinic.DoctorId;
                }
                var dbFollowUps = _db.FollowUps.Include(x => x.Child)
                                      .Where(f => f.DoctorId == followUpDto.DoctorId && f.ChildId == followUpDto.ChildId)
                                      .OrderByDescending(x => x.CurrentVisitDate)
                                      .ToList();
                List<FollowUpDTO> followUpDTOs = _mapper.Map<List<FollowUpDTO>>(dbFollowUps);

                foreach (var dto in followUpDTOs)
                {
                    var child = dbFollowUps.FirstOrDefault(f => f.Id == dto.Id)?.Child;
                    if (child != null && dto.CurrentVisitDate != default)
                    {
                        int gender = child.Gender == "Girl" ? 2 : 1;
                        int ageInMonths = (dto.CurrentVisitDate.Year - child.DOB.Year) * 12
                                        + dto.CurrentVisitDate.Month - child.DOB.Month
                                        + (dto.CurrentVisitDate.Day >= child.DOB.Day ? 0 : -1);
                        if (ageInMonths < 0) ageInMonths = 0;
                        var nr = _db.NormalRanges.FirstOrDefault(x => x.Age == ageInMonths && x.Gender == gender);
                        if (nr != null)
                        {
                            dto.WeightMin = nr.WeightMin;
                            dto.WeightMax = nr.WeightMax;
                            dto.HeightMin = nr.HeightMin;
                            dto.HeightMax = nr.HeightMax;
                            dto.OfcMin = nr.OfcMin;
                            dto.OfcMax = nr.OfcMax;
                        }
                    }
                }

                return new Response<List<FollowUpDTO>>(true, null, followUpDTOs);
            }
            catch (Exception ex)
            {
                return new Response<List<FollowUpDTO>>(false, $"An error occurred: {ex.Message}", null);
            }
        }

        private static void GetPDFHeading(Document document, String headingText)
        {
            Font ColFont = FontFactory.GetFont(FontFactory.HELVETICA, 26, Font.BOLD);
            Chunk chunkCols = new Chunk(headingText, ColFont);
            Paragraph chunkParagraph = new Paragraph();
            chunkParagraph.Alignment = Element.ALIGN_CENTER;
            chunkParagraph.Add(chunkCols);
            document.Add(chunkParagraph);
            document.Add(new Paragraph(""));
            document.Add(new Chunk("\n"));
        }

        protected PdfPCell CreateCell(string value, string color, int colpan, string alignment, string table)
        {
            Font font = FontFactory.GetFont(FontFactory.HELVETICA, 11);
            if (color == "bold" || color == "backgroudLightGray")
            {
                font = FontFactory.GetFont(FontFactory.HELVETICA_BOLD, 11);
                font.Size = 11;
            }

            if (table == "inwordamount")
            {
                font = FontFactory.GetFont(FontFactory.HELVETICA, 11, Font.ITALIC);
            }

            if (color == "unbold")
            {
                font = FontFactory.GetFont(FontFactory.HELVETICA, 11);
            }

            if (color == "sitetitle")
            {
                font = FontFactory.GetFont(FontFactory.HELVETICA, 16);
            }

            // if (table != "description" && color != "backgroudLightGray") {
            //     font.Size = 7;
            // }
            PdfPCell cell = new PdfPCell(new Phrase(value, font));
            cell.BorderColor = GrayColor.LightGray;
            if (color == "backgroudLightGray")
            {
                cell.BackgroundColor = new BaseColor(224, 218, 218);

                //  cell.BackgroundColor = GrayColor.LightGray;
                cell.FixedHeight = 20f;
            }
            if (color == "LightGreen")
            {
                cell.BackgroundColor = new BaseColor(159, 226, 191);
                cell.FixedHeight = 20f;
            }
            if (alignment == "right")
            {
                cell.HorizontalAlignment = Element.ALIGN_RIGHT;
            }
            if (alignment == "left")
            {
                cell.HorizontalAlignment = Element.ALIGN_LEFT;
            }
            if (alignment == "center")
            {
                cell.HorizontalAlignment = Element.ALIGN_CENTER;
            }
            cell.Colspan = colpan;
            if (table == "description")
            {
                cell.Border = 0;
                cell.Padding = 2f;
            }
            if (table == "scheduleRecords")
            {
                cell.FixedHeight = 15f;
            }

            if (table == "invoiceRecords" || table == "inwordamount")
            {
                cell.FixedHeight = 18f;
            }

            return cell;
        }

        // Brand-name cell for the "Last Dose"/"Next Dose" recurring-vaccine row (lowertable2):
        // same look as CreateCell(..., "scheduleRecords") but shrinks the font one step at a
        // time so a long brand name (e.g. "EUVICHOL-PLUS") stays on one line instead of
        // wrapping and getting clipped by the fixed row height.
        protected PdfPCell CreateBrandCell(string value, float innerWidth)
        {
            Font font = FontFactory.GetFont(FontFactory.HELVETICA, ShrinkToFit(value, 11f, innerWidth));
            PdfPCell cell = new PdfPCell(new Phrase(value, font))
            {
                BorderColor = GrayColor.LightGray,
                HorizontalAlignment = Element.ALIGN_CENTER,
                FixedHeight = 15f,
                NoWrap = true
            };
            return cell;
        }

        protected PdfPCell CreateInvoiceCell(string value, string color, int colpan, int rowspan, string alignment)
        {
            Font font = FontFactory.GetFont(FontFactory.HELVETICA, 11);
            if (color == "bold" || color == "backgroudLightGray")
            {
                font = FontFactory.GetFont(FontFactory.HELVETICA_BOLD, 11);
                font.Size = 11;
            }

            if (color == "unbold")
            {
                font = FontFactory.GetFont(FontFactory.HELVETICA, 11);
            }

            if (color == "sitetitle")
            {
                font = FontFactory.GetFont(FontFactory.HELVETICA, 16);
            }

            PdfPCell cell = new PdfPCell(new Phrase(value, font));
            if (color == "backgroudLightGray")
            {
                cell.BackgroundColor = GrayColor.LightGray;
                cell.FixedHeight = 20f;
            }
            if (color == "LightGreen")
            {
                cell.BackgroundColor = new BaseColor(224, 218, 218);
                cell.FixedHeight = 20f;
            }
    
            if (alignment == "right")
            {
                cell.HorizontalAlignment = Element.ALIGN_RIGHT;
            }
            if (alignment == "left")
            {
                cell.HorizontalAlignment = Element.ALIGN_LEFT;
            }
            if (alignment == "center")
            {
                cell.HorizontalAlignment = Element.ALIGN_CENTER;
            }
            cell.Colspan = colpan;
            cell.Rowspan = rowspan;
            return cell;
        }

        [Owns(OwnerKind.Child, "Id")]
        [HttpGet("{Id}/{IsBrand}/{IsConsultationFee}/{InvoiceDate}/{DoctorId}/Download-Invoice-PDF")]
        public IActionResult DownloadInvoicePDF(int Id, bool IsBrand, bool IsConsultationFee, DateTime InvoiceDate,
                                                int DoctorId)
        {
            Stream stream;
            decimal amount = 0.00M;
            int count = 1;
            int col = 3;
            decimal consultaionFee = 0.00M;
            string childName = "";
            var document = new Document(PageSize.A4, 50, 50, 25, 25);

            var output = new MemoryStream();

            var writer = PdfWriter.GetInstance(document, output);
            writer.CloseStream = false;

            document.Open();

            GetPDFHeading(document, "INVOICE");
            var dbDoctor = _db.Doctors.Where(x => x.Id == DoctorId).Include(x => x.User).FirstOrDefault();
            dbDoctor.InvoiceNumber = (dbDoctor.InvoiceNumber > 0) ? dbDoctor.InvoiceNumber + 1 : 1;
            var dbChild = _db.Childs.Include("Clinic").Where(x => x.Id == Id).FirstOrDefault();
            var dbSchedules = _db.Schedules.Include(x => x.Dose)
                                  .ThenInclude(x => x.Vaccine)
                                  .Include("Brand")
                                  .Where(x => x.ChildId == Id)
                                  .ToList();
            childName = dbChild.Name;
            PdfPTable upperTable = new PdfPTable(2);
            float[] upperTableWidths = new float[] { 250f, 250f };
            upperTable.HorizontalAlignment = 0;
            upperTable.TotalWidth = 500f;
            upperTable.LockedWidth = true;

            // upperTable.DefaultCell.PaddingLeft = 4;
            upperTable.SetWidths(upperTableWidths);

            upperTable.AddCell(CreateCell("Dr " + dbDoctor.DisplayName, "bold", 1, "left", "description"));
            upperTable.AddCell(CreateCell("Invoice # " + dbDoctor.InvoiceNumber, "", 1, "right", "description"));
            upperTable.AddCell(CreateCell(dbDoctor.Qualification, "", 1, "left", "description"));

            // upperTable.AddCell(CreateCell("Date: " + Pkt.NowWall(), "", 1, "right", "description"));
            upperTable.AddCell(CreateCell("Date: " + InvoiceDate.ToString("dd-MM-yyyy"), "", 1, "right", "description"));
            upperTable.AddCell(CreateCell(dbDoctor.AdditionalInfo, "", 1, "left", "description"));
            upperTable.AddCell(CreateCell("Bill To: " + dbChild.Name, "bold", 1, "right", "description"));

            upperTable.AddCell(CreateCell(dbChild.Clinic.Name, "", 1, "left", "description"));

            // upperTable.AddCell(CreateCell("Clinic Ph: " + dbChild.Clinic.PhoneNumber, "noColor", 1, "left",
            // "description"));
            upperTable.AddCell(CreateCell("", "", 1, "right", "description"));

            if (IsConsultationFee)
            {
                consultaionFee = (int)dbChild.Clinic.ConsultationFee;
            }

            upperTable.AddCell(CreateCell("", "", 1, "left", "description"));
            upperTable.AddCell(CreateCell("", "", 1, "right", "description"));
            upperTable.AddCell(CreateCell("P: " + dbDoctor.PhoneNo, "", 1, "left", "description"));
            upperTable.AddCell(CreateCell("", "", 1, "right", "description"));
            upperTable.AddCell(CreateCell("M: " + dbDoctor.User.MobileNumber, "", 1, "left", "description"));
            upperTable.AddCell(CreateCell("", "", 1, "right", "description"));

            document.Add(upperTable);
            document.Add(new Paragraph(""));
            document.Add(new Chunk("\n"));

            // 2nd Table
            float[] widths = new float[] { 30f, 200f, 100f };
            if (IsBrand)
            {
                col = 4;
                widths = new float[] { 30f, 200f, 150f, 100f };
            }

            PdfPTable table = new PdfPTable(col);

            // table.WidthPercentage = 100;
            table.HorizontalAlignment = 0;
            table.TotalWidth = 500f;
            table.LockedWidth = true;
            table.SetWidths(widths);

            table.AddCell(CreateCell("#", "backgroudLightGray", 1, "center", "invoiceRecords"));
            table.AddCell(CreateCell("Item", "backgroudLightGray", 1, "center", "invoiceRecords"));
            if (IsBrand)
            {
                table.AddCell(CreateCell("Brand", "backgroudLightGray", 1, "center", "invoiceRecords"));
            }
            table.AddCell(CreateCell("Amount", "backgroudLightGray", 1, "center", "invoiceRecords"));

            // Rows
            table.AddCell(CreateCell(count.ToString(), "", 1, "center", "invoiceRecords"));

            // col = (col > 3) ? col - 3 : col-2;
            if (col - 2 < 2)
            {
                table.AddCell(CreateCell("Consultation Fee", "", col - 2, "center", "invoiceRecords"));
            }
            else
            {
                table.AddCell(CreateCell("Consultation Fee", "", 1, "center", "invoiceRecords"));
                table.AddCell(CreateCell("------------------", "", 1, "center", "invoiceRecords"));
            }
            table.AddCell(CreateCell(consultaionFee.ToString(), "", 1, "right", "invoiceRecords"));
            if (dbSchedules.Count != 0)
            {
                foreach (var schedule in dbSchedules)
                {
                    // date is static due to date conversion issue
                    //  && schedule.Date.Date == Pkt.NowWall().Date
                    // when we add bulk injection we don't add brandId in schedule
                    if (schedule.IsDone && schedule.BrandId > 0)
                    {
                        count++;
                        table.AddCell(CreateCell(count.ToString(), "", 1, "center", "invoiceRecords"));
                        table.AddCell(CreateCell(schedule.Dose.Vaccine.Name, "", 1, "center", "invoiceRecords"));
                        if (IsBrand)
                        {
                            table.AddCell(CreateCell(schedule.Brand.Name, "", 1, "center", "invoiceRecords"));
                        }
                        var brandAmount =
                            _db.BrandAmounts.Where(x => x.BrandId == schedule.BrandId && x.DoctorId == DoctorId).FirstOrDefault();
                        if (brandAmount != null)
                        {
                            amount = amount + Convert.ToInt32(brandAmount.SalePrice);
                            table.AddCell(CreateCell(brandAmount.SalePrice.ToString(), "", 1, "right", "invoiceRecords"));
                        }
                        else
                        {
                            table.AddCell(CreateCell("0", "", 1, "right", "invoiceRecords"));
                        }
                    }
                }
            }

            // table.AddCell(CreateCell("Total(PKR)", "", col - 1, "right", "invoiceRecords"));
            // add consultancy fee
            if (IsConsultationFee)
            {
                amount = amount + (int)dbChild.Clinic.ConsultationFee;
            }

            _db.SaveChanges();
            document.Add(table);

            document.Add(new Paragraph(""));
            document.Add(new Chunk("\n"));

            // Table 3 for description above amounts table
            PdfPTable bottomTable = new PdfPTable(2);
            float[] bottomTableWidths = new float[] { 200f, 200f };
            bottomTable.HorizontalAlignment = 0;
            bottomTable.TotalWidth = 400f;
            bottomTable.LockedWidth = true;
            bottomTable.SetWidths(bottomTableWidths);

            bottomTable.AddCell(CreateCell("Thank you for your visit", "bold", 1, "left", "description"));
            bottomTable.AddCell(CreateCell("Total Amount: " + amount.ToString() + "/-", "bold", 1, "right", "description"));

            var imgcellLeft = CreateCell("", "", 1, "left", "description");
            imgcellLeft.PaddingTop = 5;
            bottomTable.AddCell(imgcellLeft);

            document.Close();
            output.Seek(0, SeekOrigin.Begin);
            stream = output;

            //}
            var FileName = FileNamePart(childName) + "_Invoice" + "_" +
                           Pkt.NowWall().Date.ToString("yy") + ".pdf";
            return File(stream, "application/pdf", FileName);
        }

        // Serve saved invoice PDF by invoiceId (QR code target — used by insurance companies)
        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [HttpGet("invoice/{invoiceId}/invoice-file")]
        public IActionResult GetInvoiceFileById(string invoiceId)
        {
            var invoice = _db.Invoices.FirstOrDefault(i => i.InvoiceId == invoiceId);
            if (invoice == null)
                return NotFound(new { message = "Invoice not found." });

            if (invoice.IsVoided)
            {
                var html = $@"<!DOCTYPE html>
<html>
<head><meta charset='UTF-8'><title>Invoice Cancelled</title></head>
<body style='font-family:Arial,sans-serif;text-align:center;padding:60px;background:#f9f9f9'>
  <div style='max-width:500px;margin:auto;background:#fff;padding:40px;border-radius:8px;box-shadow:0 2px 8px rgba(0,0,0,0.1)'>
    <h2 style='color:#d32f2f'>&#9888; INVOICE CANCELLED</h2>
    <p>Invoice <strong>{invoiceId}</strong> has been cancelled and is no longer valid.</p>
    <p>Replaced by Invoice: <strong>{invoice.SupersededBy ?? "N/A"}</strong></p>
    <p style='color:#666;font-size:14px'>Please request the updated invoice from the clinic.</p>
  </div>
</body>
</html>";
                return new ContentResult { Content = html, ContentType = "text/html", StatusCode = 200 };
            }

            return ServeInvoiceFile(invoice);
        }

        // Serve saved invoice PDF by childId + scheduleDate (used by VacParent)
        [Owns(OwnerKind.Child, "childId")]
        [HttpGet("{childId}/{scheduleDate}/invoice-file")]
        public IActionResult GetInvoiceFileByDate(long childId, DateTime scheduleDate)
        {
            var doseIds = _db.Schedules
                .Where(s => s.ChildId == childId && s.Date.Date == scheduleDate.Date && s.IsDone == true)
                .Select(s => s.DoseId)
                .ToList();
            var invoice = _db.Invoices
                .FirstOrDefault(i => i.ChildId == childId && doseIds.Contains(i.DoseId) && i.IsVoided == false);

            // Only the parent's own download counts: the clinic's re-download uses this route too. A caller without
            // a valid token still counts, because a parent whose token has died is served here while Auth is in Log mode.
            var role = AuthContext.Current?.Role;
            if (invoice != null && invoice.ParentDownloadedAt == null && (role == null || role == "PARENT"))
            {
                invoice.ParentDownloadedAt = DateTime.UtcNow;
                _db.Entry(invoice).State = EntityState.Modified;
                _db.SaveChanges();
            }

            return ServeInvoiceFile(invoice);
        }

        // Returns warning info so VacDoc can alert the doctor before editing
        [Owns(OwnerKind.Child, "childId")]
        [HttpGet("{childId}/{scheduleDate}/invoice-warning")]
        public IActionResult GetInvoiceWarning(long childId, DateTime scheduleDate)
        {
            var doseIds = _db.Schedules
                .Where(s => s.ChildId == childId && s.Date.Date == scheduleDate.Date && s.IsDone == true)
                .Select(s => s.DoseId)
                .ToList();
            var invoice = _db.Invoices
                .FirstOrDefault(i => i.ChildId == childId && doseIds.Contains(i.DoseId) && i.IsVoided == false);

            if (invoice == null)
                return Ok(new { parentDownloaded = false, invoiceId = (string)null });

            return Ok(new { parentDownloaded = invoice.ParentDownloadedAt != null, invoiceId = invoice.InvoiceId });
        }

        private IActionResult ServeInvoiceFile(Invoice invoice)
        {
            if (invoice == null || string.IsNullOrEmpty(invoice.PdfPath))
                return NotFound(new { message = "Invoice not yet generated by clinic." });

            var fullPath = Path.Combine(_host.ContentRootPath, invoice.PdfPath);
            if (!System.IO.File.Exists(fullPath))
                return NotFound(new { message = "Invoice file missing on server." });

            var bytes = System.IO.File.ReadAllBytes(fullPath);
            var child = _db.Childs.Find(invoice.ChildId);
            return File(bytes, "application/pdf", InvoiceFileName(child?.Name, invoice.InvoiceId));
        }

        // One name for the same invoice wherever it is downloaded: Patient_Name_Invoice_26004857.pdf
        private static string InvoiceFileName(string childName, string invoiceNumber) =>
            $"{FileNamePart(childName)}_Invoice_{invoiceNumber}.pdf";

        private string GenerateSequentialInvoiceNumber()
        {
            var yearPrefix = DateTime.UtcNow.Year.ToString().Substring(2);
            // Read the numbers only, never the rows: loaded rows stay tracked, and every later SaveChanges of the
            // same request re-checks all of them (it made issuing one invoice take seconds).
            var validInvoiceNumbers = _db.Invoices
                .Where(i => i.InvoiceId.StartsWith(yearPrefix))
                .Select(i => i.InvoiceId)
                .ToList()
                .Where(id => long.TryParse(id.Substring(2), out _))
                .Select(id => long.Parse(id.Substring(2)))
                .ToList();
            var next = validInvoiceNumbers.Any() ? validInvoiceNumbers.Max() + 1 : 1;
            return $"{yearPrefix}{next:D6}";
        }

        // Issue-Invoice-PDF is the same signed-in issuing call under a name the VPK Assistant APK shim does not
        // rewrite to the read-only Verification route (see PA_INVOICE_APK_DOWNLOAD_SPEC.md).
        [HttpGet("{Id}/{ScheduleDate}/{InvoiceDate}/{ConsultationFee}/Verify-Invoice-PDF")]
        [HttpGet("{Id}/{ScheduleDate}/{InvoiceDate}/{ConsultationFee}/Issue-Invoice-PDF")]
        public IActionResult DownloadInvoicePDFUpdated(int Id, DateTime ScheduleDate, DateTime InvoiceDate, int ConsultationFee)
        {
            var output = CreateInvoiceCell(Id, ScheduleDate, InvoiceDate, ConsultationFee, out var invoiceNumber);
            if (output == null)
            {
                return NotFound(new { message = "Child not found." });
            }
            FinancialAudit.Stamp(_db, "InvoiceIssue", childId: Id, detail: new { scheduleDate = ScheduleDate, consultationFee = ConsultationFee });
            _db.SaveChanges();

            // Convert Id to long before using Find()
            long childId = (long)Id;
            var dbChild = _db.Childs.Find(childId);

            if (dbChild == null)
            {
                return NotFound(new { message = "Child not found." });
            }

            return File(output.ToArray(), "application/pdf", InvoiceFileName(dbChild.Name, invoiceNumber));
        }

        [HttpGet("{Id}/{ScheduleDate}/{InvoiceDate}/{ConsultationFee}/Verification-Invoice-PDF")]
        public IActionResult VerificationInvoicePDFUpdated(int Id, DateTime ScheduleDate, DateTime InvoiceDate, int ConsultationFee)
        {
            // Public (opened from a shared link / iframe). READ-ONLY: serves the PDF saved when a signed-in user issued
            // the invoice. It never allocates a number, voids a row or writes a fee.
            long childId = Id;
            var dbChild = _db.Childs.Find(childId);
            if (dbChild == null) return NotFound(new { message = "Child not found." });

            var doseIds = _db.Schedules
                .Where(s => s.ChildId == childId && s.Date.Date == ScheduleDate.Date && s.IsDone == true)
                .Select(s => s.DoseId)
                .ToList();
            var invoice = _db.Invoices
                .FirstOrDefault(i => i.ChildId == childId && doseIds.Contains(i.DoseId) && i.IsVoided == false);
            if (invoice == null || string.IsNullOrEmpty(invoice.PdfPath))
                return NotFound(new { message = "Invoice not yet generated by clinic." });

            var fullPath = Path.Combine(_host.ContentRootPath, invoice.PdfPath);
            if (!System.IO.File.Exists(fullPath))
                return NotFound(new { message = "Invoice file missing on server." });

            var fileName = InvoiceFileName(dbChild.Name, invoice.InvoiceId);
            Response.Headers.Add("X-Frame-Options", "ALLOWALL");
            Response.Headers.Add("Content-Disposition", $"inline; filename={fileName}");
            return File(System.IO.File.ReadAllBytes(fullPath), "application/pdf");
        }

        // One invoice at a time, from reading the last number until the new one is saved. Without it, two people issuing
        // together got the same number, and the second PDF replaced the first (Resources/Invoices/{number}.pdf), so one
        // family could open another family's invoice. The API runs as a single process, so a lock in memory is enough.
        private static readonly object InvoiceIssueLock = new object();

        private MemoryStream CreateInvoiceCell(int Id, DateTime ScheduleDate, DateTime InvoiceDate, int ConsultationFee, out string invoiceNumber)
        {
            lock (InvoiceIssueLock)
                return CreateInvoiceCellCore(Id, ScheduleDate, InvoiceDate, ConsultationFee, out invoiceNumber);
        }

        private MemoryStream CreateInvoiceCellCore(int Id, DateTime ScheduleDate, DateTime InvoiceDate, int ConsultationFee, out string invoiceNumber)
        {
            invoiceNumber = null;
            int amount = 0;
            int count = 0;
            int consultaionFee = ConsultationFee;
            string childName = "";
            var document = new Document(PageSize.A4, 60, 60, 30, 30);
            var output = new MemoryStream();
            var writer = PdfWriter.GetInstance(document, output);
            writer.CloseStream = false;

            document.Open();

            // Access db data
            var dbChild = _db.Childs.Include(x => x.Clinic)
                                    .ThenInclude(x => x.Doctor)
                                    .ThenInclude(y => y.User)
                                    .Where(x => x.Id == Id)
                                    .FirstOrDefault();
            if (dbChild == null)
            {
                return null;
            }

            var dbDoctor = dbChild.Clinic.Doctor;
            var DoctorId = dbDoctor.Id;

            dbDoctor.InvoiceNumber = (dbDoctor.InvoiceNumber > 0) ? dbDoctor.InvoiceNumber + 1 : 1;

            var dbSchedules = _db.Schedules.Include(x => x.Dose)
                                  .ThenInclude(x => x.Vaccine)
                                  .Include(x => x.Brand)
                                  .Where(x => x.ChildId == Id && x.Date.Date == ScheduleDate.Date && x.IsSkip != true &&
                                              x.IsDone == true && x.IsDisease != true)
                                  .ToList();
            var latestSchedule = dbSchedules.OrderByDescending(s => s.GivenDate).FirstOrDefault();
            DateTime givendate = latestSchedule?.GivenDate ?? Pkt.NowWall();

            childName = dbChild.Name;
            var doseId = latestSchedule?.Dose?.Id ?? 0;
            if (doseId == 0)
            {
                throw new Exception("Dose ID not found for generating invoice number.");
            }
            invoiceNumber = GenerateSequentialInvoiceNumber();

            // Table 1 for description above amounts table
            PdfPTable upperTable = new PdfPTable(2);
            float[] upperTableWidths = new float[] { 250f, 250f };
            upperTable.HorizontalAlignment = 0;
            upperTable.TotalWidth = 470f;
            upperTable.LockedWidth = true;
            upperTable.SetWidths(upperTableWidths);

            upperTable.AddCell(CreateCell(dbDoctor.DisplayName, "bold", 1, "left", "description"));

            // image code start
            var imgPath = Path.Combine(_host.ContentRootPath, dbChild.Clinic.MonogramImage);

            if (System.IO.File.Exists(imgPath))
            {
                Image img = LoadHeaderLogo(writer, imgPath);
                img.ScaleAbsolute(160f, 50f);
                PdfPCell imageCell = new PdfPCell(img, false)
                {
                    Colspan = 1,
                    Rowspan = 2,
                    Border = 0,
                    FixedHeight = 50f,
                    HorizontalAlignment = Element.ALIGN_RIGHT
                };
                upperTable.AddCell(imageCell);
            }
            else
            {
                PdfPCell emptyCell = new PdfPCell
                {
                    Colspan = 1,
                    Rowspan = 2,
                    Border = 0,
                    FixedHeight = 50f,
                    HorizontalAlignment = Element.ALIGN_RIGHT
                };
                upperTable.AddCell(emptyCell);
            }

            upperTable.AddCell(CreateCell(dbDoctor.AdditionalInfo, "unbold", 1, "left", "description"));

            upperTable.AddCell(CreateCell(dbChild.Clinic.Name, "bold", 1, "left", "description"));
            upperTable.AddCell(CreateCell("info@vaccinationcentre.com", "", 1, "right", "description"));
            upperTable.AddCell(CreateCell(dbChild.Clinic.Address, "unbold", 1, "left", "description"));
            upperTable.AddCell(CreateCell(givendate.ToString("dd-MM-yyyy"), "", 1, "right", "description"));
            upperTable.AddCell(CreateCell("Phone: " + dbChild.Clinic.PhoneNumber, "unbold", 1, "left", "description"));
            upperTable.AddCell(CreateCell("#StayHome #GetVaccinated", "", 1, "right", "description"));
            upperTable.AddCell(CreateCell("", "", 2, "left", "description"));

            upperTable.AddCell(CreateCell("", "", 2, "left", "description"));

            upperTable.AddCell(CreateCell("MR No: " + MrNumber(dbChild.Id), "bold", 1, "left", "description"));
            upperTable.AddCell(CreateCell("Invoice # " + invoiceNumber, "bold", 1, "right", "description"));

            document.Add(upperTable);

            // 2nd Table
            float[] widths = new float[] { 170f, 300f };
            PdfPTable childtable = new PdfPTable(2);
            childtable.HorizontalAlignment = 0;
            childtable.TotalWidth = 470f;
            childtable.LockedWidth = true;
            childtable.SetWidths(widths);
            childtable.SpacingBefore = 10;
            childtable.SpacingAfter = 10;

            childtable.AddCell(CreateCell("Name of Kid/Patient:", "backgroudLightGray", 1, "left", "invoiceRecords"));
            childtable.AddCell(CreateCell(dbChild.Name, " ", 1, "left", "invoiceRecords"));

            childtable.AddCell(CreateCell("Father/Mother/Husband Name:", "backgroudLightGray", 1, "left", "invoiceRecords"));
            childtable.AddCell(CreateCell(dbChild.FatherName, "", 1, "left", "invoiceRecords"));

            childtable.AddCell(CreateCell("Date of Birth:", "backgroudLightGray", 1, "left", "invoiceRecords"));
            childtable.AddCell(CreateCell(dbChild.DOB.ToString("dd/MM/yyyy"), "", 1, "left", "invoiceRecords"));

            childtable.AddCell(CreateCell("City:", "backgroudLightGray", 1, "left", "invoiceRecords"));
            childtable.AddCell(CreateCell(dbChild.City, " ", 1, "left", "invoiceRecords"));
            if (!String.IsNullOrEmpty(dbChild.CNIC))
            {
                childtable.AddCell(CreateCell("CNIC/Passport: ", "backgroudLightGray", 1, "left", "invoiceRecords"));
                childtable.AddCell(CreateCell(dbChild.CNIC, " ", 1, "left", "invoiceRecords"));
            }
            else
            {
                childtable.AddCell(CreateCell("", "", 1, "right", "invoiceRecords"));
                childtable.AddCell(CreateCell("", "", 1, "right", "invoiceRecords"));
            }

            _db.SaveChanges();
            document.Add(childtable);

            Paragraph vaccinetitle = new Paragraph("VACCINATION DETAILS");
            vaccinetitle.Font = FontFactory.GetFont(FontFactory.HELVETICA, 10, Font.BOLD);
            vaccinetitle.Alignment = Element.ALIGN_CENTER;
            document.Add(vaccinetitle);

            // table 3 for vaccination details
            float[] vaccinationwidths = new float[] { 10f, 70, 50, 30f, 30f, 40f };
            PdfPTable vaccinetable = new PdfPTable(6);
            vaccinetable.HorizontalAlignment = 0;
            vaccinetable.TotalWidth = 470f;
            vaccinetable.LockedWidth = true;
            vaccinetable.SetWidths(vaccinationwidths);
            vaccinetable.SpacingBefore = 10;
            vaccinetable.SpacingAfter = 50;

            vaccinetable.AddCell(CreateCell("#", " ", 1, "center", "invoiceRecords"));
            vaccinetable.AddCell(CreateCell("Vaccine", "backgroudLightGray", 1, "left", "invoiceRecords"));
            vaccinetable.AddCell(CreateCell("Brand", "backgroudLightGray", 1, "left", "invoiceRecords"));
            vaccinetable.AddCell(CreateCell("Quantity", "backgroudLightGray", 1, "center", "invoiceRecords"));
            vaccinetable.AddCell(CreateCell("Price", "backgroudLightGray", 1, "left", "invoiceRecords"));
            vaccinetable.AddCell(CreateCell("Amount", "backgroudLightGray", 1, "center", "invoiceRecords"));

            // loop start
            if (dbSchedules.Count != 0)
            {
                foreach (var schedule in dbSchedules)
                {
                    if (schedule.IsDone == true)
                    {
                        count++;
                        vaccinetable.AddCell(CreateCell(count.ToString(), "", 1, "center", "invoiceRecords"));
                        vaccinetable.AddCell(CreateCell(schedule.Dose.Vaccine.Name, "", 1, "left", "invoiceRecords"));
                        // Assuming 'schedule' is defined and contains the necessary properties
                        var childId = schedule.ChildId;
                        var doctorId = schedule.Child.Clinic.DoctorId;
                        var clinicId = schedule.Child.ClinicId;

                        // Retrieve the brand amount
                        var brandAmount = _db.BrandAmounts
                            .FirstOrDefault(x => x.BrandId == schedule.BrandId && x.DoctorId == doctorId && x.Clinic.IsOnline == true);

                        // Find active (non-voided) invoice row for this dose+child
                        var activeInvoice = _db.Invoices
                            .FirstOrDefault(i => i.DoseId == schedule.Dose.Id
                                                && i.ChildId == schedule.ChildId
                                                && i.DoctorId == doctorId
                                                && i.ClinicId == schedule.Child.ClinicId
                                                && i.IsVoided == false);

                        if (activeInvoice != null)
                        {
                            // Void the old invoice row and issue a new number
                            activeInvoice.IsVoided = true;
                            activeInvoice.SupersededBy = invoiceNumber;
                            _db.Entry(activeInvoice).State = EntityState.Modified;
                            _db.SaveChanges();
                        }

                        // Always create a fresh Invoice row with the new sequential number
                        var existingInvoice = new Invoice
                        {
                            InvoiceId = invoiceNumber,
                            DoseId = schedule.Dose.Id,
                            ChildId = schedule.ChildId,
                            DoctorId = doctorId,
                            ClinicId = schedule.Child.ClinicId
                        };
                        _db.Invoices.Add(existingInvoice);

                        // Fee record: always create fresh for the new invoice number
                        if (consultaionFee != 0)
                        {
                            _db.Fee.Add(new Fee { InvoiceId = invoiceNumber, Amount = consultaionFee });
                        }

                        bool isAmountEmptyOrZero = schedule.Amount == null || schedule.Amount == 0 || schedule.Amount.ToString().Trim() == string.Empty;

                        if (brandAmount != null && isAmountEmptyOrZero)
                        {
                            existingInvoice.Amount = brandAmount.SalePrice != 0 ? brandAmount.SalePrice : 0;
                        }
                        else if (schedule.Amount != null && schedule.Amount != 0)
                        {
                            existingInvoice.Amount = (decimal)(schedule?.Amount ?? 0);
                        }
                        _db.SaveChanges();
                        _db.Entry(existingInvoice).State = EntityState.Modified;

                        if (schedule.BrandId > 0)
                        {
                            vaccinetable.AddCell(CreateCell(schedule.Brand.Name, "", 1, "left", "invoiceRecords"));
                        }
                        else
                        {
                            vaccinetable.AddCell(CreateCell(" ", "", 1, "center", "invoiceRecords"));
                        }

                        vaccinetable.AddCell(CreateCell("1", " ", 1, "right", "invoiceRecords"));

                        var brandAmount1 =
                            _db.BrandAmounts.Where(x => x.BrandId == schedule.BrandId && x.DoctorId == DoctorId && x.Clinic.IsOnline == true).FirstOrDefault();
                        if (brandAmount != null && schedule.Amount == null)
                        {
                            amount = amount + Convert.ToInt32(brandAmount.SalePrice);
                            vaccinetable.AddCell(CreateCell(brandAmount.SalePrice.ToString(), "", 1, "right", "invoiceRecords"));
                            vaccinetable.AddCell(CreateCell(brandAmount.SalePrice.ToString(), "", 1, "right", "invoiceRecords"));
                        }
                        else if (brandAmount != null && schedule.Amount != null)
                        {
                            amount = amount + Convert.ToInt32(schedule.Amount);
                            vaccinetable.AddCell(CreateCell(schedule.Amount.ToString(), "", 1, "right", "invoiceRecords"));
                            vaccinetable.AddCell(CreateCell(schedule.Amount.ToString(), "", 1, "right", "invoiceRecords"));
                        }
                        else if (brandAmount == null && schedule.Amount != null)
                        {
                            amount = amount + Convert.ToInt32(schedule.Amount);
                            vaccinetable.AddCell(CreateCell(schedule.Amount.ToString(), "", 1, "right", "invoiceRecords"));
                            vaccinetable.AddCell(CreateCell(schedule.Amount.ToString(), "", 1, "right", "invoiceRecords"));
                        }
                        else
                        {
                            vaccinetable.AddCell(CreateCell("0", "", 1, "right", "invoiceRecords"));
                            vaccinetable.AddCell(CreateCell("0", "", 1, "right", "invoiceRecords"));
                        }
                    }
                }

                if (consultaionFee != 0)
                {
                    count++;
                    vaccinetable.AddCell(CreateCell(" ", " ", 1, "left", "invoiceRecords"));
                    vaccinetable.AddCell(CreateCell(" ", " ", 1, "left", "invoiceRecords"));
                    vaccinetable.AddCell(CreateCell("Vaccination Charges", "left", 1, "left", "invoiceRecords"));
                    vaccinetable.AddCell(CreateCell("1", " ", 1, "right", "invoiceRecords"));
                    vaccinetable.AddCell(CreateCell("", " ", 1, "right", "invoiceRecords"));
                    vaccinetable.AddCell(CreateCell(consultaionFee.ToString("F2"), " ", 1, "right", "invoiceRecords"));
                }

                vaccinetable.AddCell(CreateCell(" ", " ", 1, "left", "invoiceRecords"));
                vaccinetable.AddCell(CreateCell(" ", " ", 1, "left", "invoiceRecords"));
                vaccinetable.AddCell(CreateCell("Total", "backgroudLightGray", 1, "left", "invoiceRecords"));
                vaccinetable.AddCell(CreateCell((count).ToString(), "backgroudLightGray", 1, "right", "invoiceRecords"));
                vaccinetable.AddCell(CreateCell(" ", "backgroudLightGray", 1, "right", "invoiceRecords"));
                vaccinetable.AddCell(CreateCell(("PKR " + string.Format("{0:F2}", (amount + consultaionFee))), "backgroudLightGray", 1, "right", "invoiceRecords"));
                vaccinetable.AddCell(CreateCell(" ", " ", 1, "left", "invoiceRecords"));
                vaccinetable.AddCell(CreateCell("Amount in words", " ", 1, "left", "invoiceRecords"));
                vaccinetable.AddCell(CreateCell(ConvertWholeNumber((amount + consultaionFee).ToString()) + " Only", " ", 4,
                                                "left", "inwordamount"));
            }

            // loop end
            document.Add(vaccinetable);

            // First Table: Quick Links and Other Information
            PdfPTable bottomTable = new PdfPTable(2);
            float[] bottomTableWidths = new float[] { 235f, 235f };
            bottomTable.HorizontalAlignment = Element.ALIGN_LEFT;
            bottomTable.TotalWidth = 470f;
            bottomTable.LockedWidth = true;
            bottomTable.SetWidths(bottomTableWidths);

            // Ensure `currentDate` and `footerFont` are properly initialized
            var footerFont = new Font(Font.HELVETICA, 8, Font.NORMAL);
            var currentDate = Pkt.NowWall().ToString("yyyy-MM-dd");

            // Adding cells to the bottom table
            PdfPCell CreateCellWithMargin(string text, string style, int colspan, string alignment, string description, float topMargin = 0)
            {
                var cell = CreateCell(text, style, colspan, alignment, description);
                cell.PaddingTop = topMargin;
                return cell;
            }

            bottomTable.AddCell(CreateCell(" ", "bold", 2, "left", "description"));
            bottomTable.AddCell(CreateCell("Quick links: ", "", 2, "left", "description"));

            bottomTable.AddCell(CreateCell("vaccinationcentre.com", "", 1, "left", "description"));
            bottomTable.AddCell(CreateCellWithMargin("Web: vaccinationcentre.com", "", 1, "right", "description", topMargin: -0)); // Adjust topMargin as needed
            bottomTable.AddCell(CreateCell("vaccinationcentre.com/vaccines", "", 1, "left", "description"));
            bottomTable.AddCell(CreateCellWithMargin("Phone/WhatsApp: +923335196658", "", 1, "right", "description", topMargin: -0)); // Adjust topMargin as needed
            bottomTable.AddCell(CreateCell("vaccinationcentre.com/schedule", "", 1, "left", "description"));
            bottomTable.AddCell(CreateCellWithMargin("Email: info@vaccinationcentre.com", "", 1, "right", "description", topMargin: -0)); // Adjust topMargin as needed
            bottomTable.WriteSelectedRows(0, -1, 65, 85, writer.DirectContent);

            PdfPTable footerTable = new PdfPTable(1);
            footerTable.TotalWidth = 470f;
            footerTable.LockedWidth = true;

            Font footerFont1 = FontFactory.GetFont(FontFactory.HELVETICA, 10);
            Phrase footerPhrase = new Phrase();
            var statementText = "This is an electronically generated invoice and doesn't require signature/stamp. Printed On : " + currentDate;
            Chunk statementChunk = new Chunk(statementText, footerFont1);
            footerPhrase.Add(statementChunk);
            PdfPCell footerCell = new PdfPCell(footerPhrase)
            {
                HorizontalAlignment = Element.ALIGN_LEFT,
                Border = Rectangle.NO_BORDER,
                PaddingTop = -70f,
                PaddingBottom = 300f,
            };

            // Add the footer cell to the table
            bottomTable.AddCell(footerCell);

            footerTable.AddCell(footerCell);
            footerTable.WriteSelectedRows(0, -1, 65, 60, writer.DirectContent);

            var baseUrl = "https://myapi.vaccinationcentre.com/api";
            var childData = _db.Childs.Include(x => x.Clinic)
                            .ThenInclude(x => x.Doctor)
                            .ThenInclude(y => y.User)
                            .FirstOrDefault(x => x.Id == Id);

            var childDTO = new ChildDTO
            {
                Id = childData.Id,
                Name = childData.Name ?? "Unknown",
                FatherName = childData.FatherName ?? "Unknown",
            };

            var qrCodeUrl = VerifyQrUrl(childData?.Clinic?.Doctor, "invoice", $"{baseUrl}/child/invoice/{invoiceNumber}/invoice-file");
            try
            {

                using (QRCodeGenerator qrGenerator = new QRCodeGenerator())
                using (QRCodeData qrCodeData = qrGenerator.CreateQrCode(qrCodeUrl, QRCodeGenerator.ECCLevel.Q))
                {
                    var qrCode = new BitmapByteQRCode(qrCodeData);
                    byte[] qrCodeImage = qrCode.GetGraphic(20);
                    using (MemoryStream ms = new MemoryStream(qrCodeImage))
                    {
                        var pdfQrCode = VectorQrImage(writer, qrCodeData, 60f);
                        pdfQrCode.ScaleAbsolute(80f, 80f);

                        float pageWidth = document.PageSize.Width;
                        float qrCodeXPosition = (pageWidth - pdfQrCode.ScaledWidth) / 2;

                        float qrCodeYPosition = 23f;

                        pdfQrCode.SetAbsolutePosition(qrCodeXPosition, qrCodeYPosition);
                        writer.DirectContent.AddImage(pdfQrCode);
                    }
                }



            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error generating QR code: {ex.Message}");
            }
            document.Close();

            // Autosave PDF to disk — always overwrites so edits replace the previous version
            output.Seek(0, SeekOrigin.Begin);
            var invoiceForPath = _db.Invoices.FirstOrDefault(i => i.DoseId == doseId && i.ChildId == Id && i.IsVoided == false);
            if (invoiceForPath != null)
            {
                var invoicesFolder = Path.Combine(_host.ContentRootPath, "Resources", "Invoices");
                Directory.CreateDirectory(invoicesFolder);
                var filePath = Path.Combine(invoicesFolder, $"{invoiceForPath.InvoiceId}.pdf");
                System.IO.File.WriteAllBytes(filePath, output.ToArray());
                invoiceForPath.PdfPath = $"Resources/Invoices/{invoiceForPath.InvoiceId}.pdf";
                _db.Entry(invoiceForPath).State = EntityState.Modified;
                _db.SaveChanges();
                output.Seek(0, SeekOrigin.Begin);
            }

            return output;
        }

        [Owns(OwnerKind.Child, "Id")]
        [HttpGet("{Id}/{ScheduleDate}/{InvoiceDate}/{ConsultationFee}/Download-Invoice-PDF")]
        public IActionResult GenerateVerifyInvoicePdf(int Id, DateTime ScheduleDate, DateTime InvoiceDate, int ConsultationFee)
        {
            // This is the signed-in step that issues the invoice (number, row, saved PDF). The public iframe below
            // only reads what was saved, so an anonymous request can never issue or void an invoice.
            var issued = CreateInvoiceCell(Id, ScheduleDate, InvoiceDate, ConsultationFee, out _);
            if (issued == null) return NotFound(new { message = "Child not found." });
            FinancialAudit.Stamp(_db, "InvoiceIssue", childId: Id, detail: new { scheduleDate = ScheduleDate, consultationFee = ConsultationFee });
            _db.SaveChanges();

            var fileUrl = $"https://myapi.vaccinationcentre.com/api/Child/{Id}/{ScheduleDate:yyyy-MM-dd}/{InvoiceDate:yyyy-MM-dd}/{ConsultationFee}/Verification-Invoice-PDF";

            string htmlContent = $@"
                                    <!DOCTYPE html>
                                    <html lang='en'>
                                    <head>
                                        <meta charset='UTF-8'>
                                        <meta name='viewport' content='width=device-width, initial-scale=1.0'>
                                        <title>QR Code Viewer</title>
                                    </head>
                                    <body style='font-family: Arial, sans-serif; text-align: center; padding: 20px;'>
                                        <h1>Immunization Record</h1>
                                        <p><a href='{fileUrl}' target='_blank'>click here</a> to view the details.</p>
                                        <iframe src='{fileUrl}' width='600' height='700' style='border: 1px solid #ccc;'></iframe>
                                    </body>
                                    </html>";

            return new ContentResult
            {
                Content = htmlContent,
                ContentType = "text/html",
                StatusCode = 200
            };
        }

        // functions to convert amount to words
        private static String ones(String Number)
        {
            int _Number = Convert.ToInt32(Number);
            String name = "";
            switch (_Number)
            {
                case 1:
                    name = "One";
                    break;
                case 2:
                    name = "Two";
                    break;
                case 3:
                    name = "Three";
                    break;
                case 4:
                    name = "Four";
                    break;
                case 5:
                    name = "Five";
                    break;
                case 6:
                    name = "Six";
                    break;
                case 7:
                    name = "Seven";
                    break;
                case 8:
                    name = "Eight";
                    break;
                case 9:
                    name = "Nine";
                    break;
            }
            return name;
        }

        private static String tens(String Number)
        {
            int _Number = Convert.ToInt32(Number);
            String name = null;
            switch (_Number)
            {
                case 10:
                    name = "Ten";
                    break;
                case 11:
                    name = "Eleven";
                    break;
                case 12:
                    name = "Twelve";
                    break;
                case 13:
                    name = "Thirteen";
                    break;
                case 14:
                    name = "Fourteen";
                    break;
                case 15:
                    name = "Fifteen";
                    break;
                case 16:
                    name = "Sixteen";
                    break;
                case 17:
                    name = "Seventeen";
                    break;
                case 18:
                    name = "Eighteen";
                    break;
                case 19:
                    name = "Nineteen";
                    break;
                case 20:
                    name = "Twenty";
                    break;
                case 30:
                    name = "Thirty";
                    break;
                case 40:
                    name = "Fourty";
                    break;
                case 50:
                    name = "Fifty";
                    break;
                case 60:
                    name = "Sixty";
                    break;
                case 70:
                    name = "Seventy";
                    break;
                case 80:
                    name = "Eighty";
                    break;
                case 90:
                    name = "Ninety";
                    break;
                default:
                    if (_Number > 0)
                    {
                        name = tens(Number.Substring(0, 1) + "0") + " " + ones(Number.Substring(1));
                    }
                    break;
            }
            return name;
        }

        private static String ConvertWholeNumber(String Number)
        {
            string word = "";
            try
            {
                bool beginsZero = false;  // tests for 0XX
                bool isDone = false;      // test if already translated
                double dblAmt = (Convert.ToDouble(Number));

                // if ((dblAmt > 0) && number.StartsWith("0"))

                if (dblAmt > 0)
                {
                    // test for zero or digit zero in a nuemric

                    beginsZero = Number.StartsWith("0");

                    int numDigits = Number.Length;
                    int pos = 0;        // store digit grouping
                    String place = "";  // digit grouping name:hundres,thousand,etc...
                    switch (numDigits)
                    {
                        case 1:  // ones' range
                            word = ones(Number);
                            isDone = true;
                            break;
                        case 2:  // tens' range
                            word = tens(Number);
                            isDone = true;
                            break;
                        case 3:  // hundreds' range
                            pos = (numDigits % 3) + 1;
                            place = " Hundred ";
                            break;
                        case 4:  // thousands' range
                        case 5:
                        case 6:
                            pos = (numDigits % 4) + 1;
                            place = " Thousand ";
                            break;
                        case 7:  // millions' range
                        case 8:
                        case 9:
                            pos = (numDigits % 7) + 1;
                            place = " Million ";
                            break;
                        case 10:  // Billions's range
                        case 11:
                        case 12:
                            pos = (numDigits % 10) + 1;
                            place = " Billion ";
                            break;
                        // add extra case options for anything above Billion...

                        default:
                            isDone = true;
                            break;
                    }
                    if (!isDone)
                    {
                        // if transalation is not done, continue...(Recursion comes in now!!)

                        if (Number.Substring(0, pos) != "0" && Number.Substring(pos) != "0")
                        {
                            try
                            {
                                word = ConvertWholeNumber(Number.Substring(0, pos)) + place + ConvertWholeNumber(Number.Substring(pos));
                            }
                            catch
                            {
                            }
                        }
                        else
                        {
                            word = ConvertWholeNumber(Number.Substring(0, pos)) + ConvertWholeNumber(Number.Substring(pos));
                        }

                        // check for trailing zeros
                        // if (beginsZero) word = " and " + word.Trim();
                    }

                    // ignore digit grouping names

                    if (word.Trim().Equals(place.Trim())) word = "";
                }
            }
            catch
            {
            }
            return word.Trim();
        }

        [Owns(OwnerKind.Child, "Id")]
        // Move a patient to another clinic of the SAME doctor (doctor only, no PA permission).
        // No billing/PA guard by owner decision: reports (P&L, Dashboard, PA cash handover) attribute
        // past doses and cash by the patient's CURRENT clinic, so moving a patient with billing shifts
        // that history to the new clinic (the app warns in the confirm dialog).
        [RolesOnly("DOCTOR", "SUPERADMIN")]
        [HttpPost("{id:long}/move-clinic")]
        public Response<string> MoveClinic(long id, [FromQuery] long toClinicId)
        {
            var child = _db.Childs.FirstOrDefault(c => c.Id == id);
            if (child == null) return new Response<string>(false, "Patient not found", null);
            if (!CallerGuard.OwnsChild(_db, id)) return new Response<string>(false, "Not allowed", null);

            var from = _db.Clinics.FirstOrDefault(c => c.Id == child.ClinicId);
            var to = _db.Clinics.FirstOrDefault(c => c.Id == toClinicId);
            if (to == null) return new Response<string>(false, "Target clinic not found", null);
            if (from == null || from.DoctorId != to.DoctorId || !CallerGuard.OwnsClinic(_db, toClinicId))
                return new Response<string>(false, "You can only move a patient between your own clinics", null);
            if (from.Id == to.Id) return new Response<string>(false, "Patient is already in this clinic", null);


            child.ClinicId = to.Id;
            _db.PaActivityLogs.Add(new PaActivityLog
            {
                DoctorId = from.DoctorId,
                ClinicId = to.Id,
                PatientId = child.Id,
                ActionCode = "PatientClinicMoved",
                Description = $"Patient moved: {child.Name} from {from.Name} to {to.Name}",
                Notes = $"{{\"fromClinicId\":{from.Id},\"toClinicId\":{to.Id}}}",
                ActionDate = DateTime.UtcNow
            });
            _db.SaveChanges();
            return new Response<string>(true, null, $"Moved to {to.Name}");
        }

        [HttpPut]
        public Response<ChildDTO> Put([FromBody] ChildDTO childDTO)
        {
            TextInfo textInfo = new CultureInfo("en-US", false).TextInfo;
            childDTO.Name = textInfo.ToTitleCase(childDTO.Name);
            childDTO.FatherName = textInfo.ToTitleCase(childDTO.FatherName);

            {
                var dbChild = _db.Childs.Include(x => x.User).FirstOrDefault(c => c.Id == childDTO.Id);
                if (dbChild == null) return new Response<ChildDTO>(false, "Child not found", null);
                // Existing stored numbers are grandfathered: validate only when number/code changes.
                if (dbChild.User != null &&
                    (childDTO.MobileNumber != dbChild.User.MobileNumber || childDTO.CountryCode != dbChild.User.CountryCode))
                {
                    var phoneErr = PhoneRules.Check(childDTO.CountryCode, childDTO.MobileNumber, out var phoneNorm);
                    if (phoneErr != null) return new Response<ChildDTO>(false, phoneErr, null);
                    childDTO.MobileNumber = phoneNorm;
                }
                dbChild.Name = childDTO.Name;
                dbChild.Email = childDTO.Email;
                dbChild.Guardian = childDTO.Guardian;
                dbChild.FatherName = childDTO.FatherName;
                dbChild.Gender = childDTO.Gender;
                dbChild.City = childDTO.City;
                dbChild.IsEPIDone = childDTO.IsEPIDone;
                dbChild.IsVerified = childDTO.IsVerified;
                dbChild.IsInactive = childDTO.IsInactive;
                dbChild.IsPAApprove = dbChild.AddedByPaId == null ? true : childDTO.IsPAApprove;
                dbChild.Nationality = childDTO.Nationality;
                dbChild.Agent = childDTO.Agent;
                dbChild.AgentId = childDTO.AgentId;
                dbChild.CNIC = childDTO.CNIC;
                var dbUser = dbChild.User;

                // A patient's mobile number lives on its PARENT User account, and that account is
                // shared by every sibling registered on the same number. Login ID = the account's
                // MobileNumber + CountryCode, so a patient "gets the new login" by ending up on an
                // account that holds the new number. See NUMBER_CHANGE_SIBLINGS_SPEC.md.
                bool numberChanged = dbUser.MobileNumber != childDTO.MobileNumber
                                  || dbUser.CountryCode != childDTO.CountryCode;
                if (!numberChanged)
                {
                    _db.SaveChanges();
                    return new Response<ChildDTO>(true, null, childDTO);
                }

                // Other patients on the old account. If there are any, the doctor must choose who
                // moves with this patient (nothing pre-ticked). MoveSiblingIds == null means the
                // client has not been asked yet; an empty list means "only this patient".
                var siblings = _db.Childs
                    .Where(c => c.UserId == dbUser.Id && c.Id != dbChild.Id)
                    .ToList();
                if (siblings.Count > 0 && childDTO.MoveSiblingIds == null)
                {
                    childDTO.Siblings = siblings
                        .Select(c => new SiblingDTO { Id = c.Id, Name = c.Name })
                        .ToList();
                    return new Response<ChildDTO>(false,
                        "Other patients use this number. Choose who moves with this patient.",
                        childDTO)
                    { IsWarning = true, RuleCode = "SiblingsOnNumber" };
                }

                var tickedIds = childDTO.MoveSiblingIds ?? new List<long>();
                if (tickedIds.Any(id => siblings.All(c => c.Id != id)))
                    return new Response<ChildDTO>(false, "A selected patient is not on this number.", null);

                var moving = new List<Child> { dbChild };
                moving.AddRange(siblings.Where(c => tickedIds.Contains(c.Id)));
                bool anyStaying = siblings.Any(c => !tickedIds.Contains(c.Id));

                // Existing PARENT account already holding the new number AND country code (login
                // matches both, so a different country code is not the same login).
                var targetUser = _db.Users
                    .Include(x => x.Childs)
                    .FirstOrDefault(x => x.MobileNumber == childDTO.MobileNumber
                                      && x.CountryCode == childDTO.CountryCode
                                      && x.UserType == "PARENT"
                                      && x.Id != dbUser.Id);

                string loginId = "+" + childDTO.CountryCode + "-" + childDTO.MobileNumber;

                if (targetUser != null)
                {
                    // Same-name guard over every patient being moved. Client re-sends with IsSkip
                    // set true to proceed.
                    bool nameClash = moving.Any(m => targetUser.Childs.Any(c =>
                        c.Name.Equals(m.Name, StringComparison.OrdinalIgnoreCase)));
                    if (nameClash && !childDTO.IsSkip)
                    {
                        return new Response<ChildDTO>(false,
                            "This number already belongs to an account that also has a patient with the same name as one being moved. Merging will show two patients with this name under the same login. Merge anyway?",
                            childDTO)
                        { IsWarning = true, RuleCode = "MergeNameClash" };
                    }

                    // Merge: existing account wins (its password/login are kept; its stamp is
                    // not rotated so the family already on it stays signed in).
                    foreach (var m in moving)
                    {
                        m.UserId = targetUser.Id;
                        m.User = targetUser;
                    }
                    if (!anyStaying) _db.Users.Remove(dbUser);
                    _db.SaveChanges();
                    int total = _db.Childs.Count(c => c.UserId == targetUser.Id);
                    return new Response<ChildDTO>(true,
                        $"Patient attached to the existing account. Login ID is now {loginId}. This number now shows {total} patient(s).",
                        childDTO);
                }

                if (!anyStaying)
                {
                    // Everyone on the account moves: rename in place, password kept. Rotate the
                    // stamp so devices still logged in under the old number are signed out.
                    dbUser.CountryCode = childDTO.CountryCode;
                    dbUser.MobileNumber = childDTO.MobileNumber;
                    dbUser.SecurityStamp = Guid.NewGuid().ToString();
                    _db.SaveChanges();
                    return new Response<ChildDTO>(true, $"Number changed. Login ID is now {loginId}.", childDTO);
                }

                // Some patients stay on the old number: the movers get a new account (new login)
                // with the same password, so the family keeps one password.
                var newUser = new User
                {
                    MobileNumber = childDTO.MobileNumber,
                    CountryCode = childDTO.CountryCode,
                    Password = dbUser.Password,
                    UserType = "PARENT"
                };
                foreach (var m in moving) newUser.Childs.Add(m);
                _db.Users.Add(newUser);
                _db.SaveChanges();
                return new Response<ChildDTO>(true,
                    $"{moving.Count} patient(s) moved. Login ID is now {loginId} (same password). {siblings.Count - (moving.Count - 1)} patient(s) stay on the old number.",
                    childDTO);
            }
        }

        // What deleting this patient would leave behind: given doses (stock consumed), invoices (money)
        // and open assignments. The Patients page shows this before asking the doctor what to do.
        [Owns(OwnerKind.Child, "Id")]
        [HttpGet("{id}/delete-preview")]
        public Response<VaccineAPI.Services.PatientDeleteService.Footprint> DeletePreview(long id)
        {
            var child = _db.Childs.FirstOrDefault(c => c.Id == id);
            if (child == null)
                return new Response<VaccineAPI.Services.PatientDeleteService.Footprint>(false, "Child not found", null);
            return new Response<VaccineAPI.Services.PatientDeleteService.Footprint>(
                true, null, VaccineAPI.Services.PatientDeleteService.Preview(_db, child));
        }

        // mode: omitted = plain delete (refused when the patient has given doses or invoices),
        //       "reverse" = put consumed stock back, then delete. Money is never voided here: invoices
        //       stay in Payment Reconciliation tagged "Patient deleted" for the doctor to cancel.
        [Owns(OwnerKind.Child, "Id")]
        [HttpDelete("{id}")]
        public Response<string> Delete(int Id, [FromQuery] string userType = null, [FromQuery] long? paId = null,
                                       [FromQuery] string mode = null)
        {
            bool byPa = !string.IsNullOrWhiteSpace(userType) && userType.Equals("PA", StringComparison.OrdinalIgnoreCase);
            if (byPa)
            {
                var child = _db.Childs.Find((long)Id);
                if (child == null)
                    return new Response<string>(false, "Child not found", null);

                if (child.AddedByPaId == null || child.AddedByPaId != paId)
                    return new Response<string>(false, "You can only delete patients you added yourself.", null);

                if (child.CreatedAt == null || Pkt.ToPkt(child.CreatedAt.Value).Date != Pkt.Today())
                    return new Response<string>(false, "You can only delete a patient on the same day they were added.", null);
            }

            var dbChild = _db.Childs.Include(x => x.User)
                              .ThenInclude(x => x.Childs)
                              .Include(x => x.Schedules)
                              .Include(x => x.FollowUps)
                              .Where(c => c.Id == Id)
                              .FirstOrDefault();
            if (dbChild == null)
            {
                return new Response<string>(false, "Child not found", null);
            }

            using var tx = _db.Database.BeginTransaction();
            var inv = new VaccineAPI.Services.InventoryTransactionService(_db);
            var fp = VaccineAPI.Services.PatientDeleteService.Preview(_db, dbChild);
            bool reverse = string.Equals(mode, "reverse", StringComparison.OrdinalIgnoreCase);
            bool keepStock = string.Equals(mode, "keep", StringComparison.OrdinalIgnoreCase);
            if (fp.HasFootprint)
            {
                if (byPa)
                    return new Response<string>(false,
                        "This patient already has given doses or invoices. Ask the doctor to delete or deactivate them.", null)
                        { RuleCode = "PATIENT_HAS_ENTRIES" };
                if (!reverse && !keepStock)
                    return new Response<string>(false,
                        "This patient has given doses or invoices. Choose to reverse stock and delete, delete without reversing stock, or deactivate the patient.", null)
                        { RuleCode = "PATIENT_HAS_ENTRIES" };
                VaccineAPI.Services.PatientDeleteService.Reverse(_db, dbChild, fp, inv, reverse);
            }

            // Audit first, in the same SaveChanges as the delete: who deleted which patient, and the
            // name, so no row that outlives the patient is ever anonymous.
            VaccineAPI.Services.PatientDeleteService.AddAudit(_db, dbChild, fp,
                byPa ? "PA" : "DOCTOR", byPa ? (paId ?? 0) : VaccineAPI.Services.PatientDeleteService.DoctorIdOf(_db, dbChild),
                fp.HasFootprint ? (keepStock ? "keep" : "reverse") : "none");

            // Doses waiting for batch details die with the patient record; consumed batches keep
            // their ledger rows (the vial was really used) unless the doctor chose to reverse them above.
            inv.VoidPendingForSchedules(dbChild.Schedules.Select(x => x.Id));
            _db.Schedules.RemoveRange(dbChild.Schedules);
            _db.FollowUps.RemoveRange(dbChild.FollowUps);
            if (dbChild.User.Childs.Count == 1) _db.Users.Remove(dbChild.User);
            _db.Childs.Remove(dbChild);
            inv.SaveAndAssert();
            tx.Commit();
            return new Response<string>(true, fp.HasFootprint
                ? (keepStock ? "Patient deleted. Stock was not changed. Payments stay in Payment Reconciliation until you cancel them."
                : "Stock restored and patient deleted. Payments stay in Payment Reconciliation until you cancel them.")
                : "Child is deleted successfully", null);
        }

        // EPI Plus: inserts the child's historical government-EPI doses as already-Done rows,
        // dated at the real EPI-programme age offsets, BEFORE the doctor's own clinic-template
        // loop runs (that loop's MinGap floor reads these rows once persisted). Every rule below
        // is an independent DOB check — EPI's own vaccine composition changed at different dates
        // for different antigens, so bracket membership alone never decides more than one antigen.
        // Batches all inserts into ONE SaveChanges() call, wrapped by the caller in try/catch —
        // this replaces the old per-row SaveChanges() that let a single bad DoseId (134/135, which
        // never existed in this DB) abort the whole registration mid-loop for DOB>2018 children.
        private void InsertEpiHistoryDoses(ChildDTO childDTO)
        {
            var dob = childDTO.DOB.Date;
            var now = DateTime.UtcNow;
            // "Mark as Given" (default, IsEpiScheduleOnly false/absent) — unchanged from before:
            // every EPI-programme dose below is inserted as already-administered history, exactly
            // as this method has always behaved. "Schedule Only" (IsEpiScheduleOnly true) inserts
            // the identical dose set at the identical dates computed below, but not-yet-given — so
            // they read as ordinary Due/Missed rows instead of EPI-given history. Every DOB-bracket
            // and date calculation below is untouched; only whether AddEpiDose marks the row done
            // changes.
            var markAsGiven = !childDTO.IsEpiScheduleOnly;

            void AddEpiDose(long doseId, DateTime date)
            {
                if (_db.Schedules.Any(x => x.ChildId == childDTO.Id && x.DoseId == doseId)) return;
                _db.Schedules.Add(new Schedule
                {
                    ChildId = childDTO.Id,
                    DoseId = doseId,
                    Date = date,
                    IsDone = markAsGiven,
                    GivenDate = markAsGiven ? date : (DateTime?)null,
                    DoneAt = markAsGiven ? now : (DateTime?)null,
                    DiseaseYear = "",
                });
            }

            // At Birth — BCG, OPV 0, Hep B birth dose. Universal for every EPI Plus child.
            AddEpiDose(1, dob);
            AddEpiDose(3, dob);
            AddEpiDose(102, dob);

            // Combo dose (Hib/HBV/DPT/OPV, ± IPV bundled into the name) at 6/10/14 weeks.
            // Bracket 1 (DOB < 1 Jan 2002) used a no-Hib formulation — real DoseIds 159/160/161
            // (confirmed live via VacAdmin, 2026-08-05), NOT the 148/149/150 the original spec
            // assumed. Every later bracket uses the standard Hib-inclusive combo, 34/35/36.
            var comboDoseIds = dob < new DateTime(2002, 1, 1)
                ? new[] { 159L, 160L, 161L }
                : new[] { 34L, 35L, 36L };
            AddEpiDose(comboDoseIds[0], dob.AddDays(42));
            AddEpiDose(comboDoseIds[1], dob.AddDays(70));
            AddEpiDose(comboDoseIds[2], dob.AddDays(98));

            // IPV — two independent introduction dates, tracked as its own standalone dose
            // (153/154, VaccineId 87) separate from whatever the combo dose above already implies.
            // IPV1: EPI introduced it 24 Aug 2015; a child counts if they were already 6 weeks old
            // on/after that date, i.e. DOB >= 24 Aug 2015 - 42 days = 13 Jul 2015.
            // IPV2: EPI introduced a second dose ~2021 (SAGE Oct 2020 rec); a child counts only if
            // they were still 14 weeks old or younger when IPV2 rolled out, i.e. DOB >= (IPV2 intro
            // date - 98 days). Placeholder IPV2 intro date of 1 Jan 2021 used pending an exact date.
            if (dob >= new DateTime(2015, 7, 13))
            {
                AddEpiDose(153, dob.AddDays(42));
                if (dob >= new DateTime(2020, 9, 25))
                    AddEpiDose(154, dob.AddDays(70));
            }

            // Rota — EPI introduced 1 Jan 2018. A child counts as long as they were 6 weeks old
            // on/after that date (DOB >= 1 Jan 2018 - 42 days = 20 Nov 2017), REGARDLESS of the
            // child's age at registration today — this is a historical-fact backfill, never gated
            // by Rota dose 1's own 111-day MaxAge safety ceiling (that ceiling only applies to a
            // fresh, today-administered dose in the ordinary non-EPI clinic flow).
            if (dob >= new DateTime(2017, 11, 20))
            {
                AddEpiDose(64, dob.AddDays(42));
                AddEpiDose(65, dob.AddDays(70));
            }

            // Measles vs MR — EPI switched to the MR combo 1 Jul 2021; a child gets MR only if they
            // turned 9 months old on/after that date, i.e. DOB >= 1 Jul 2021 - 9 months = 1 Oct 2020.
            // Dose 2 sits in the 12-15 month bracket (DOB+395 days), not the older 15/18-month slot.
            if (dob >= new DateTime(2020, 10, 1))
            {
                AddEpiDose(113, dob.AddMonths(9));
                AddEpiDose(114, dob.AddDays(395));
            }
            else
            {
                AddEpiDose(151, dob.AddMonths(9));
                AddEpiDose(152, dob.AddDays(395));
            }

            // TCV — EPI had no typhoid vaccine at all until Sindh's Nov 2019 catch-up campaign /
            // early-2020 routine introduction. A child counts only if they turned 9 months old
            // on/after 1 Jan 2021, i.e. DOB >= 1 Jan 2021 - 9 months = 1 Apr 2020. Uses the same
            // DoseId as regular Typhoid (30) — TCV is not a separate row in this DB; the PDF layer
            // is responsible for the "TCV" display label, not this insert.
            if (dob >= new DateTime(2020, 4, 1))
            {
                AddEpiDose(30, dob.AddMonths(9));
            }

            // PCV — brackets before EPI added PCV (DOB < 1 Jan 2009) get nothing here; the
            // age-at-registration clinic tiering for those children is handled by the caller
            // (ordinary clinic-dose loop), not this EPI-history insert. Given alongside the
            // combo dose at the same 6/10/14-week visits (was wrongly offset one visit late —
            // 70/98/112 — landing PCV 1 on the 10-week visit instead of 6-week; fixed 2026-08-07).
            if (dob >= new DateTime(2009, 1, 1))
            {
                AddEpiDose(41, dob.AddDays(42));
                AddEpiDose(42, dob.AddDays(70));
                AddEpiDose(43, dob.AddDays(98));
            }
        }

        // Oral vaccines in this catalog (user, 2026-08-07) — everything else in the EPI Plus
        // catch-up set is injectable. Used only to cap visit composition below; has no bearing
        // on dosing/cutoff logic elsewhere.
        private static readonly HashSet<long> OralCatchUpDoseIds = new HashSet<long>
        {
            131, // Vitamin A
            157, 158, // Cholera 1/2
            3, // OPV 0 (not actually catch-up-scheduled, listed for completeness)
            64, 65, 112, // Rota (Rotarix) 1/2/3
        };

        // EPI Plus: PCV, toddler-booster/Tdap, Cholera, and the fixed clinic-dose set, all
        // clinic top-ups added on top of the EPI-history rows above — every one of these
        // depends on EITHER what EPI already gave (PCV) OR the child's age at registration
        // TODAY (toddler booster/Tdap), never on the doctor's generic DoctorSchedules template.
        // Cholera is included here NOT because EPI ever gave it (it never did — this is a
        // supplementary/outbreak vaccine, not routine EPI) but because every EPI Plus child
        // still needs it scheduled like any regular child; it must never be marked Done via
        // this path.
        //
        // Visit pacing (user, 2026-08-07): a real clinic visit gives at most 2 injectables +
        // 1 oral dose. Doses that don't fit the current visit roll to the next one, dated
        // +28 days OR that dose's own MinGap from its predecessor in the same series — whichever
        // is later. This replaces the old approach of hardcoding every dose to `today` or a
        // fixed `+3mo`/`+6mo` offset, which dumped 7+ doses on a single same-day visit and left
        // Cholera stuck at a DOB-derived date decades in the past whenever that date had already
        // elapsed by the time the child registers as EPI Plus.
        private void InsertEpiClinicTopUps(ChildDTO childDTO)
        {
            var dob = childDTO.DOB.Date;
            var today = Pkt.Today();
            var ageDays = (today - dob).Days;

            bool AlreadyExists(long doseId) =>
                _db.Schedules.Any(x => x.ChildId == childDTO.Id && x.DoseId == doseId);
            int MinGapDays(long doseId) => _db.Doses.Where(x => x.Id == doseId)
                .Select(x => x.MinGap).FirstOrDefault() ?? 28;

            // Each series is an ordered list of DoseIds (dose 1, dose 2, dose 3, ...) — the
            // planner enqueues dose 1 for every series first (clinical priority order below),
            // then walks each series' own later doses only once its predecessor has actually
            // been assigned a real visit date, using THAT date + the predecessor's own MinGap
            // as the earliest the next dose may land. This is what correctly spreads e.g.
            // Chickenpox 2 out from Chickenpox 1's real assigned visit, instead of both landing
            // on the same day just because both were seeded with a flat "today".
            var seriesQueue = new List<long[]>();
            void EnqueueSeries(params long[] doseIds)
            {
                var remaining = doseIds.Where(d => !AlreadyExists(d)).ToArray();
                if (remaining.Length > 0) seriesQueue.Add(remaining);
            }

            // PCV clinic top-up: EPI already gave dose 1 for DOB >= 1 Jan 2009 (see
            // InsertEpiHistoryDoses) — those children need only the booster. Everyone born before
            // that got no PCV from EPI at all, so the clinic adds an age-appropriate catch-up
            // series, each dose spaced by its own MinGap via the series planner below.
            if (dob >= new DateTime(2009, 1, 1))
            {
                EnqueueSeries(66);
            }
            else if (ageDays < 180) // < 6 months: full 3-dose primary + booster
            {
                EnqueueSeries(41, 42, 43, 66);
            }
            else if (ageDays < 365) // 6-12 months: 2 primary doses + booster
            {
                EnqueueSeries(41, 42, 66);
            }
            else if (ageDays < 730) // 12-23 months: 2 doses, 8 weeks apart (CDC PCV13 catch-up
                                     // guidance) - NOT a 3rd primary dose, no booster follow-on.
            {
                EnqueueSeries(41, 42);
            }
            else // 24 months and up (includes teens/adults): single dose, no further doses.
                 // Per CDC PCV13 catch-up guidance the 24-59mo and 5y+ tiers both resolve to
                 // exactly one dose - there is no age ceiling above which PCV stops being given,
                 // but past 24 months it is always exactly one dose, never a multi-dose series.
            {
                EnqueueSeries(41);
            }

            // Toddler booster vs Tdap — cutoff at 7 years (user decision, 2026-08-04).
            EnqueueSeries(ageDays < 2555 ? 57 : 136);

            // Fixed clinic doses — added unconditionally for every EPI Plus child, same as the
            // final reconciled mock. These do NOT depend on the doctor's own DoctorSchedules
            // template; EPI Plus guarantees this exact set regardless of what a given doctor has
            // configured generically. Each is its own 2-dose series, spaced by its own MinGap.
            EnqueueSeries(62, 63); // Chickenpox 1/2
            EnqueueSeries(44, 45); // MMR 1/2
            EnqueueSeries(70, 71); // Hepatitis A 1/2

            // MenACWY: age at registration >= 2 years gets dose 1 only, no dose-2 placeholder
            // queued at all — matching the existing brand-based give-time skip rule
            // (ScheduleController.cs, MENACTRA age>2y / NIMENRIX age>1y auto-skips dose 2), but
            // applied here upfront since EPI Plus registration already knows the child's age and
            // there's no reason to pre-schedule a dose-2 row that will just sit there or need
            // manual skipping later for the common case. Under 2 years still gets the normal
            // 2-dose series (give-time brand choice decides that case, same as any regular child).
            if (ageDays >= 730)
            {
                EnqueueSeries(59); // MenACWY 1 only
            }
            else
            {
                EnqueueSeries(59, 60); // MenACWY 1/2
            }

            // HPV — girls only, all 3 doses (46/47/141), spaced by each dose's own MinGap.
            if (childDTO.Gender == "Girl")
            {
                EnqueueSeries(46, 47, 141);
            }

            // Cholera — never an EPI dose (supplementary/outbreak vaccine, not routine EPI), but
            // still needs scheduling for every EPI Plus child. Its real-world due date is
            // DOB+12mo/DOB+13mo; if that's still in the future, keep it there (unchanged from
            // before). If it's already in the past (the common case for an EPI Plus child
            // registering well past infancy), it re-anchors into the same today-onward
            // catch-up visit queue as everything else here (user, 2026-08-07) instead of sitting
            // permanently "overdue" at a date years gone. Always IsDone=false — never marked
            // Done through this path, since the government programme never actually gave it.
            var cholera1Date = dob.AddMonths(12);
            if (cholera1Date > today)
            {
                if (!AlreadyExists(157)) _db.Schedules.Add(new Schedule
                { ChildId = childDTO.Id, DoseId = 157, Date = cholera1Date, IsDone = false, DiseaseYear = "" });
                var cholera2Date = dob.AddMonths(13);
                if (!AlreadyExists(158)) _db.Schedules.Add(new Schedule
                { ChildId = childDTO.Id, DoseId = 158, Date = cholera2Date, IsDone = false, DiseaseYear = "" });
            }
            else
            {
                EnqueueSeries(157, 158);
            }

            // Typhoid (30) — the standing non-EPI repeating dose. Routed through the same visit
            // planner as a single-dose series (user, 2026-08-07: "our rule is 2 injectables per
            // visit" applies here too) instead of being force-inserted at `today` unconditionally
            // — that older approach could push a visit to 3 injectables (e.g. alongside
            // Pneumococcal + Tdap) since it never counted against the cap. No-op if the
            // EPI-history TCV insert already created DoseId 30 for this child (AlreadyExists
            // check inside EnqueueSeries), since that's the one-time historical record, not this
            // repeating entry — same non-suppression relationship as always.
            EnqueueSeries(30);

            // --- Visit planner: assign every queued series' doses to real visit dates, at most
            // 2 injectables + 1 oral per visit. A series' next dose becomes eligible once its
            // predecessor's real assigned visit date + that predecessor DoseId's own MinGap has
            // passed — so dose 2/3 of a series is spaced from its OWN predecessor's actual date,
            // never a flat guess, and a short-MinGap series isn't held back waiting on a
            // longer-MinGap series elsewhere in the queue.
            var visitDate = today;
            int injectablesThisVisit = 0;
            int oralsThisVisit = 0;
            var cursor = seriesQueue.Select(s => 0).ToArray(); // index into each series' next unplaced dose
            var notBefore = seriesQueue.Select(_ => today).ToArray(); // per-series earliest-allowed date

            // At each step: among series whose next dose is already eligible for the CURRENT
            // visit (its notBefore <= visitDate) and whose type (oral/injectable) still has room
            // this visit, place the first one found (series priority order). If nothing is
            // placeable — visit is full, or every remaining series' next dose isn't eligible yet
            // — advance visitDate to the EARLIEST notBefore among remaining series (never a fixed
            // shared floor), floored at +28 days from the current visit. This lets a
            // short-MinGap series (e.g. Chickenpox/MMR at ~90d) get its dose 2 visit as soon as
            // it's actually due, instead of waiting on a long-MinGap series (e.g. Hepatitis A at
            // 180d) to also become eligible first.
            bool AnyRemaining() => cursor.Select((c, i) => c < seriesQueue[i].Length).Any(x => x);
            while (AnyRemaining())
            {
                int placeIdx = -1;
                for (int i = 0; i < seriesQueue.Count; i++)
                {
                    if (cursor[i] >= seriesQueue[i].Length) continue;
                    if (notBefore[i] > visitDate) continue;
                    var doseId = seriesQueue[i][cursor[i]];
                    bool isOral = OralCatchUpDoseIds.Contains(doseId);
                    bool hasRoom = isOral ? oralsThisVisit < 1 : injectablesThisVisit < 2;
                    if (hasRoom) { placeIdx = i; break; }
                }

                if (placeIdx >= 0)
                {
                    var doseId = seriesQueue[placeIdx][cursor[placeIdx]];
                    bool isOral = OralCatchUpDoseIds.Contains(doseId);
                    if (isOral) oralsThisVisit++; else injectablesThisVisit++;

                    _db.Schedules.Add(new Schedule
                    {
                        ChildId = childDTO.Id,
                        DoseId = doseId,
                        Date = visitDate,
                        IsDone = false,
                        DiseaseYear = "",
                    });

                    var thisDoseFloor = visitDate.AddDays(MinGapDays(doseId));
                    cursor[placeIdx]++;
                    if (cursor[placeIdx] < seriesQueue[placeIdx].Length) notBefore[placeIdx] = thisDoseFloor;
                }
                else
                {
                    var remainingIdx = Enumerable.Range(0, seriesQueue.Count)
                        .Where(i => cursor[i] < seriesQueue[i].Length).ToArray();
                    var earliestNotBefore = remainingIdx.Min(i => notBefore[i]);
                    var floor = visitDate.AddDays(28);
                    visitDate = earliestNotBefore > floor ? earliestNotBefore : floor;
                    injectablesThisVisit = 0;
                    oralsThisVisit = 0;
                }
            }

            // Vitamin A — oral, infinite/repeating bottom-table dose. Intentionally NOT routed
            // through the visit planner above (unlike Typhoid) — it's gated purely on age
            // (<1825 days), always lands on `today`, and as an oral dose sharing that day with
            // whatever the planner already placed in the very first visit would only ever
            // collide with Cholera's own oral slot; keeping it a simple direct add avoids that
            // ambiguity. The 1825-day (5-year) cutoff is a genuine exclusion for older children,
            // not a missing rule, so it stays gated explicitly.
            if (ageDays < 1825 && !AlreadyExists(131))
            {
                _db.Schedules.Add(new Schedule
                { ChildId = childDTO.Id, DoseId = 131, Date = today, IsDone = false, DiseaseYear = "" }); // Vitamin A
            }
        }

        // Date Function
        protected DateTime calculateDate(DateTime date, int GapInDays)
        {
            // Months: codes 401-460 = 1-60 months
            if (GapInDays >= 401 && GapInDays <= 460)
                return date.AddMonths(GapInDays - 400);
            // Extended months: 4109, 4110, 4113, 4114
            else if (GapInDays == 4109)
                return date.AddMonths(109);
            else if (GapInDays == 4110)
                return date.AddMonths(110);
            else if (GapInDays == 4113)
                return date.AddMonths(113);
            else if (GapInDays == 4114)
                return date.AddMonths(114);
            else if (GapInDays == 4164)
                return date.AddMonths(164);
            else if (GapInDays == 462)
                return date.AddMonths(62);
            // Years: codes 3001-3020 = 1-20 years
            else if (GapInDays >= 3001 && GapInDays <= 3020)
                return date.AddYears(GapInDays - 3000);
            // Composite: 3101 = 1 Year + 2 Weeks (exact across leap years)
            else if (GapInDays == 3101)
                return date.AddYears(1).AddDays(14);
            // Days and weeks: raw AddDays
            else
                return date.AddDays(GapInDays);
        }


        public class PDFFooter : PdfPageEventHelper
        {
             private readonly Child child;
             BaseColor lightGreen = new BaseColor(159, 226, 191);
             private readonly Font footerFont = FontFactory.GetFont("Helvetica", 8f, BaseColor.Black);
             private readonly Font footerFontBold = FontFactory.GetFont("Helvetica-Bold", 8f, BaseColor.Black);

             public PDFFooter(Child postedChild)
             {
                 child = postedChild;
             }
         
             public override void OnEndPage(PdfWriter writer, Document document)
             {
             base.OnEndPage(writer, document);
             PdfContentByte cb = writer.DirectContent;
                if (child != null && child.Clinic != null)
             {
             var clinic = child.Clinic;
             var clinicName = clinic.Name ?? "";
             var regNo = clinic.RegNo ?? "";
             var address = clinic.Address ?? "";
             var phoneNumber = clinic.PhoneNumber ?? "";
             var email = "https://vaccinationcentre.com";
             float footerY = 85; 
             float footerHeight = 110;

             string footer =
                 "Vaccines may cause fever, localized redness, and pain. This schedule is valid for all airports, airlines, embassies, and schools of world. We " +
                 "always use the best available vaccine brand/manufacturer. With time and ongoing research, vaccine brands may differ for future doses." +
                 " Disclaimer: This schedule provides recommended dates for immunization based on the individual date of birth, past immunization, and disease history." +
                 "Your consultant may update the due dates or add/remove vaccines." + clinicName + ", its management, or staff hold no responsibility for any loss or" +
                 "damage due to any vaccines given or change/s in schedule. *OHF = vaccine given at other health facility (not by " + clinicName + ")." +
                 "\nPrinted on: " + Pkt.NowWall().ToString("yyyy-MM-dd") + ".";
           
             footer = footer.Replace(Environment.NewLine, string.Empty).Replace("  ", string.Empty);

             Font georgia = FontFactory.GetFont("Georgia", 8f);
             Chunk beginning = new Chunk(footer, georgia);

             PdfPTable tabFot = new PdfPTable(1);
             tabFot.SetTotalWidth(new float[] { 510f });
             tabFot.DefaultCell.HorizontalAlignment = Element.ALIGN_JUSTIFIED;

             PdfPCell cell = new PdfPCell(new Phrase(beginning));
             cell.Border = 0;
             cell.PaddingLeft = -21f;
             cell.PaddingTop = 28f;
             cell.PaddingRight = 21f;
             // cell.PaddingBottom = -85f;
             tabFot.AddCell(cell);

             // Write the main footer
             tabFot.WriteSelectedRows(0, -85, 65, 135, cb);

             // Clinic details (if available)
     

             Phrase phrase = new Phrase();
                 // phrase.Add(new Chunk($"", footerFontBold));
                 // if (!string.IsNullOrEmpty(regNo))
                 //     phrase.Add(new Chunk($"({regNo})", footerFont));
                 // phrase.Add(new Chunk($" Printed on: " + Pkt.NowWall().ToString("yyyy-MM-dd"), footerFont));
                 // ColumnText.ShowTextAligned(cb, Element.ALIGN_LEFT, phrase, document.LeftMargin + 5, footerHeight, 0);

                        // 3-column table for address, phone, email
             PdfPTable contactTable = new PdfPTable(2);
             contactTable.TotalWidth = document.PageSize.Width - document.LeftMargin - document.RightMargin;
             contactTable.SetWidths(new float[] { 3,  2 });

            var boldFont = FontFactory.GetFont("Helvetica-Bold", 10f, BaseColor.Black);
            var normalFont = FontFactory.GetFont("Helvetica", 10f, BaseColor.Black);
            Phrase AddressPhrase = new Phrase();
            AddressPhrase.Add(new Chunk($"{clinicName},", boldFont));
            AddressPhrase.Add(new Chunk($"{address}", normalFont));
            PdfPCell addressCell = new PdfPCell(AddressPhrase)
            {
                Border = Rectangle.TOP_BORDER | Rectangle.LEFT_BORDER | Rectangle.BOTTOM_BORDER,
                HorizontalAlignment = Element.ALIGN_LEFT,
                PaddingTop = 8,
                BackgroundColor = new BaseColor(159, 226, 191)
            };
           
            Phrase emailPhrase = new Phrase();
            // emailPhrase.Add(new Chunk("Site: ", boldFont));
            emailPhrase.Add(new Chunk($"{email}", normalFont));
            // emailPhrase.Add(new Chunk("\nPhone: ", boldFont));
            emailPhrase.Add(new Chunk($"\n{phoneNumber}", normalFont));

            PdfPCell emailCell = new PdfPCell(emailPhrase)
            {
                Border = Rectangle.TOP_BORDER | Rectangle.RIGHT_BORDER | Rectangle.BOTTOM_BORDER,
                HorizontalAlignment = Element.ALIGN_RIGHT,
                Padding = 5,
                BackgroundColor = new BaseColor(159, 226, 191)
            };

            contactTable.AddCell(addressCell);
            // contactTable.AddCell(phoneCell);
            contactTable.AddCell(emailCell);
            contactTable.WriteSelectedRows(0, -1, document.LeftMargin, footerY - 30, cb);
              }
              else
              {
                 float footerY = 85; 
                 ColumnText.ShowTextAligned(
                     cb,
                     Element.ALIGN_LEFT,
                     new Phrase("Clinic details not found", footerFont),
                     document.LeftMargin + 5,
                     footerY,
                     0
                 );
              }
           }
        }

        // Public read-only record for the vaccinepk.com/verify page (Doctor 1 QR flow).
        // Accepts whatever MR format is printed on a document: the plain child id (everything
        // printed now), or the older "YYYY-id"/"YY-id" (records) and "yy"+id (PID card).
        [HttpGet("VerifyRecord")]
        public IActionResult VerifyRecord([FromQuery] string mr)
        {
            var compact = new string((mr ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray());
            var candidates = new List<long>();
            var dashed = System.Text.RegularExpressions.Regex.Match(compact, @"^(?:\d{2}|\d{4})[-_](\d{1,10})$");
            if (dashed.Success)
            {
                candidates.Add(long.Parse(dashed.Groups[1].Value));
            }
            else if (compact.Length > 0 && compact.Length <= 12 && compact.All(char.IsDigit))
            {
                var plain = long.Parse(compact);
                candidates.Add(plain);
                // Older PID cards: the 2-digit year followed by the child id. Only for a number never
                // issued as an MR number: a deleted child's 20131 must say "no record", not show child 131.
                if (compact.Length > 3 && int.TryParse(compact.Substring(0, 2), out var yy)
                    && yy >= 20 && yy <= Pkt.NowWall().Year % 100
                    && plain > (_db.Childs.Max(c => (long?)c.Id) ?? 0))
                {
                    candidates.Add(long.Parse(compact.Substring(2)));
                }
            }
            if (candidates.Count == 0)
                return NotFound(new { message = "Please enter a valid MR No." });

            Child child = null;
            foreach (var id in candidates)
            {
                child = _db.Childs
                    .Include(c => c.Clinic).ThenInclude(cl => cl.Doctor)
                    .FirstOrDefault(c => c.Id == id);
                if (child != null) break;
            }
            if (child == null)
                return NotFound(new { message = "No record found for this MR No." });

            var given = _db.Schedules
                .Include(s => s.Brand)
                .Include(s => s.Dose).ThenInclude(d => d.Vaccine)
                .Where(s => s.ChildId == child.Id && s.IsDone && s.GivenDate != null
                            && s.IsDisease != true && s.IsSkip != true)
                .OrderBy(s => s.GivenDate).ThenBy(s => s.Id)
                .ToList();

            var doctor = child.Clinic?.Doctor;
            var doctorLine = doctor == null ? "" :
                string.IsNullOrWhiteSpace(doctor.AdditionalInfo)
                    ? doctor.DisplayName
                    : $"{doctor.DisplayName} - {doctor.AdditionalInfo}";

            return Ok(new
            {
                Status = given.Count > 0 ? "Vaccinated" : "Not vaccinated",
                MrNo = child.Id,
                Name = child.Name,
                FatherName = child.FatherName,
                Passport = child.CNIC,
                City = child.City,
                Vaccines = given.Select(s => new
                {
                    Vaccine = s.Dose?.Vaccine?.Name ?? "",
                    Brand = s.Brand?.Name ?? "",
                    Manufacturer = !string.IsNullOrWhiteSpace(s.Manufacturer) ? s.Manufacturer : (s.Brand?.Manufacturer ?? ""),
                    BatchLot = s.Lot ?? "",
                    DateGiven = s.GivenDate.Value.ToString("dd MMM yyyy"),
                    Validity = s.Validity != null ? GetYearOrMonthFromDays((int)s.Validity) : ""
                }).ToList(),
                Doctor = doctorLine,
                Center = child.Clinic == null ? "" : $"{child.Clinic.Name} ({child.Clinic.RegNo})"
            });
        }

        // Public read-only invoice summary for the vaccinepk.com/verify invoice QR flow.
        [HttpGet("VerifyInvoice")]
        public IActionResult VerifyInvoice([FromQuery] string inv)
        {
            var invoiceNo = new string((inv ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray());
            if (invoiceNo.Length == 0 || invoiceNo.Length > 40)
                return NotFound(new { message = "Please enter a valid Invoice No." });

            var rows = _db.Invoices.Where(i => i.InvoiceId == invoiceNo).ToList();
            if (rows.Count == 0)
                return NotFound(new { message = "No invoice found for this Invoice No." });

            var voided = rows.FirstOrDefault(r => r.IsVoided);
            if (voided != null)
            {
                return Ok(new
                {
                    Status = "Cancelled",
                    InvoiceNo = invoiceNo,
                    ReplacedBy = voided.SupersededBy ?? ""
                });
            }

            var childId = rows[0].ChildId;
            var child = _db.Childs
                .Include(c => c.Clinic).ThenInclude(cl => cl.Doctor)
                .FirstOrDefault(c => c.Id == childId);
            if (child == null)
                return NotFound(new { message = "No invoice found for this Invoice No." });

            var doseIds = rows.Select(r => r.DoseId).ToList();
            var schedules = _db.Schedules
                .Include(s => s.Brand)
                .Include(s => s.Dose).ThenInclude(d => d.Vaccine)
                .Where(s => s.ChildId == childId && doseIds.Contains(s.DoseId) && s.IsDone && s.GivenDate != null)
                .ToList();

            var lines = rows.Select(r =>
            {
                var sch = schedules.Where(s => s.DoseId == r.DoseId)
                    .OrderByDescending(s => s.GivenDate).FirstOrDefault();
                return new
                {
                    Vaccine = sch?.Dose?.Vaccine?.Name ?? "",
                    Brand = sch?.Brand?.Name ?? "",
                    DateGiven = sch?.GivenDate?.ToString("dd MMM yyyy") ?? "",
                    Amount = r.Amount
                };
            }).ToList();

            var submissionId = schedules.Select(s => s.InvoiceSubmissionId).FirstOrDefault(x => x != null);
            DateTime? invoiceDate = null;
            if (submissionId != null)
                invoiceDate = _db.InvoiceSubmissions.Where(x => x.Id == submissionId).Select(x => (DateTime?)x.InvoiceDate).FirstOrDefault();
            if (invoiceDate == null)
                invoiceDate = schedules.Max(s => s.GivenDate);

            var charges = _db.Fee.Where(f => f.InvoiceId == invoiceNo).Sum(f => (decimal?)f.Amount) ?? 0m;
            var doctor = child.Clinic?.Doctor;
            var doctorLine = doctor == null ? "" :
                string.IsNullOrWhiteSpace(doctor.AdditionalInfo)
                    ? doctor.DisplayName
                    : $"{doctor.DisplayName} - {doctor.AdditionalInfo}";

            return Ok(new
            {
                Status = "Valid",
                InvoiceNo = invoiceNo,
                InvoiceDate = invoiceDate?.ToString("dd MMM yyyy") ?? "",
                Patient = child.Name,
                MrNo = child.Id,
                Lines = lines,
                Charges = charges,
                Total = lines.Sum(l => l.Amount) + charges,
                Doctor = doctorLine,
                Center = child.Clinic == null ? "" : $"{child.Clinic.Name} ({child.Clinic.RegNo})"
            });
        }

        [HttpGet("PIDVerify/{id}")]
        public IActionResult GeneratePIDPdf(int id)
        {
            long childId = Convert.ToInt64(id);
            var dbChild = _db.Childs.Find(childId);
            if (dbChild == null)
            {
                return NotFound(new { message = "Child not found." });
            }

            MemoryStream output = CreatePID(childId);

            if (output == null)
            {
                return NotFound(new { message = "Child not found." });
            }


            var currentDate = Pkt.NowWall().ToString("dd-MMM-yyyy");
            var fileName = $"{FileNamePart(dbChild.Name)}_PID_{currentDate}.pdf";
            return File(output.ToArray(), "application/pdf", fileName);
        }

        [Owns(OwnerKind.Child, "id")]
        [HttpGet("PID/{id}")]
        public IActionResult GenerateVerifyPID(int id)
        {
            var fileUrl = $"https://myapi.vaccinationcentre.com/api/Child/PIDPDF/{id}";

            string htmlContent = $@"
                                    <!DOCTYPE html>
                                    <html lang='en'>
                                    <head>
                                        <meta charset='UTF-8'>
                                        <meta name='viewport' content='width=device-width, initial-scale=1.0'>
                                        <title>QR Code Viewer</title>
                                    </head>
                                    <body style='font-family: Arial, sans-serif; text-align: center; padding: 20px;'>
                                        <h1>Immunization Record</h1>
                                        <p><a href='{fileUrl}' target='_blank'>click here</a> to view the details.</p>
                                        <iframe src='{fileUrl}' width='600' height='400' style='border: 1px solid #ccc;'></iframe>
                                    </body>
                                    </html>";

            return new ContentResult
            {
                Content = htmlContent,
                ContentType = "text/html",
                StatusCode = 200
            };
        }

        [Owns(OwnerKind.Child, "childId")]
        [HttpGet("PIDPDF/{childId}")]
        public IActionResult ViewPdf(int childId)
        {
            long child = Convert.ToInt64(childId);
            var dbChild = _db.Childs.Find(child);

            if (dbChild == null)
            {
                return NotFound(new { message = "Child not found." });
            }

            MemoryStream output = CreatePID(child);

            if (output == null)
            {
                return NotFound(new { message = "Child not found." });
            }

            Response.Headers.Add("X-Frame-Options", "ALLOWALL");
            Response.Headers.Add("Content-Disposition", $"inline; filename=PID_{childId}.pdf");

            return File(output.ToArray(), "application/pdf");
        }

        // Dr. Salman (Doctor.Id == 1) verifies on vaccinepk.com/verify. QR codes never prefill
        // the MR / invoice number: the visitor types it and presses Submit.
        private const string VaccinePkVerifyBase = "https://vaccinepk.com/verify/";

        private static string VerifyQrUrl(Doctor doctor, string type, string fallbackUrl) =>
            doctor?.Id == 1 ? $"{VaccinePkVerifyBase}?type={type}" : fallbackUrl;

        // One MR number everywhere: the child id, with no year (owner, 2026-12-29). The year was the
        // print year, so it changed every January and read like a registration year. VerifyRecord and
        // AgentSearch still accept the year forms on documents printed before this.
        internal static string MrNumber(long childId) => childId.ToString();

        private static bool IsTravelChild(Child child) =>
            child != null && string.Equals(child.Type, "travel", StringComparison.OrdinalIgnoreCase);

        // Same name for the doctor's download and the client's, so the two copies are indistinguishable on disk.
        // Download file names: "Danyal Siddiqi" -> "Danyal_Siddiqi" (words joined by underscore, no spaces).
        private static string FileNamePart(string name, string fallback = "Patient")
        {
            var parts = (name ?? "").Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 0 ? fallback : string.Join("_", parts);
        }

        private static string TravelPdfFileName(Child child, bool includeFuture) =>
            FileNamePart(child.Name) + "_Travel_Immunization_" + (includeFuture ? "" : "Given_") +
            Pkt.NowWall().ToString("MMMM-dd-yyyy") + ".pdf";

        // The dose order ("MenACWY 1") is internal; certificates print the vaccine name only. Only a trailing 1-2 digit
        // number is dropped, so a name like "Flu 2025" is left alone.
        public static string CertificateDoseName(string? name) =>
            System.Text.RegularExpressions.Regex.Replace(name ?? "", @"\s+\d{1,2}$", "");

        private static bool IsCustomChild(Child child) =>
            child != null && string.Equals(child.Type, "special", StringComparison.OrdinalIgnoreCase);

        // Same name the clinic's custom downloads use (portrait and landscape share it).
        private static string CustomPdfFileName(Child child, bool includeFuture) =>
            FileNamePart(child.Name) + "_Schedule" + (includeFuture ? "" : "_Given") + "_" +
            Pkt.NowWall().ToString("MMMM-dd-yyyy") + ".pdf";

        // Client routes must be provably the owner (a valid token) whatever Auth.Mode is: in Log mode the middleware
        // still serves token-less requests, and [Owns] only logs. A stranger gets the same answer as for a missing child.
        private IActionResult? DenyUnlessOwner(long childId)
        {
            if (AuthContext.Current == null)
                return StatusCode(401, new { IsSuccess = false, Unauthorized = true, Message = "Session expired. Please sign in again." });
            if (!CallerGuard.OwnsChild(_db, childId))
                return NotFound("Child not found");
            return null;
        }

        private bool CallerOwnsChild(long childId) => AuthContext.Current != null && CallerGuard.OwnsChild(_db, childId);

        // Custom (special) schedules: the same portrait / landscape documents, all or given-only, as the clinic prints.
        private IActionResult CustomPdfForClient(Child child, string layout, bool includeFuture)
        {
            bool landscape = string.Equals(layout, "landscape", StringComparison.OrdinalIgnoreCase);
            if (!landscape && !string.Equals(layout, "portrait", StringComparison.OrdinalIgnoreCase))
                return BadRequest("Unknown layout");
            if (!includeFuture && !HasGivenDose(child.Id))
                return StatusCode(409, new { IsSuccess = false, RuleCode = "NO_GIVEN_DOSE", Message = "The given-only copy is available once the first dose has been given." });
            var fileName = CustomPdfFileName(child, includeFuture);
            if (landscape)
            {
                var output = CreateCustomLandscapePdf((int)child.Id, includeFuture);
                if (output == null) return NotFound("Child not found");
                return File(output.ToArray(), "application/pdf", fileName);
            }
            var stream = CreateCustomPdf((int)child.Id, includeFuture);
            if (stream == null) return NotFound("Child not found");
            return File(stream, "application/pdf", fileName);
        }

        // Same test the given-only certificate applies to its rows (and CreateTravelPdf skips skipped doses).
        private bool HasGivenDose(long childId) =>
            _db.Schedules.Any(s => s.ChildId == childId && s.IsSkip != true && s.IsDone == true
                                   && s.GivenDate.HasValue && s.GivenDate.Value != DateTime.MinValue);

        // The certificate a logged-in client gets for a Travel child: identical to the doctor's "given only" copy.
        // With no dose given there is nothing to certify, so the client gets no certificate (the doctor's own download is unaffected).
        private IActionResult TravelCertificateForClient(Child child)
        {
            if (!HasGivenDose(child.Id))
                return StatusCode(409, new { IsSuccess = false, RuleCode = "NO_GIVEN_DOSE", Message = "The travel certificate is available once the first dose has been given." });
            var output = CreateTravelPdf((int)child.Id, includeFuture: false);
            if (output == null) return NotFound("Child not found");
            return File(output.ToArray(), "application/pdf", TravelPdfFileName(child, false));
        }

        private MemoryStream CreatePID(long childId)
        {
             var dbChild = _db.Childs
                 .Include(c => c.Clinic)
                     .ThenInclude(cl => cl.Doctor)
                 .FirstOrDefault(c => c.Id == childId);

             if (dbChild == null)
                 return null;

             if (dbChild.Clinic == null)
                 throw new Exception("Clinic information not found for this child.");

            float width = 120f * 2.83465f;
            float height = 80f * 2.83465f;
            float padding = 10f;
            var document = new Document(new Rectangle(width, height), padding, padding, padding, padding);
            var output = new MemoryStream();
            var writer = PdfWriter.GetInstance(document, output);
            writer.CloseStream = false;
            document.Open();

            PdfPTable headerTable = new PdfPTable(2);
            headerTable.WidthPercentage = 100;
            headerTable.SetWidths(new float[] { 3, 1 });

            PdfPCell textCell = new PdfPCell();
            textCell.Border = PdfPCell.NO_BORDER;
            textCell.PaddingTop = 20f;
            textCell.PaddingLeft = 20f;
            textCell.AddElement(new Paragraph("Vaccine.pk", FontFactory.GetFont(FontFactory.HELVETICA, 10)));
            textCell.AddElement(new Paragraph("IMMUNIZATION RECORD", FontFactory.GetFont(FontFactory.HELVETICA_BOLD, 12))
            {
                SpacingAfter = 0f
            });
            headerTable.AddCell(textCell);

            var logoPath = Path.Combine(Directory.GetCurrentDirectory(), "Resources", "Images", "Vaccine.pdflogo.png");
            if (System.IO.File.Exists(logoPath))
            {
                var logo = iTextSharp.text.Image.GetInstance(logoPath);
                logo.ScaleToFit(55f, 55f);
                PdfPCell logoCell = new PdfPCell(logo)
                {
                    Border = PdfPCell.NO_BORDER,
                    HorizontalAlignment = Element.ALIGN_LEFT
                };
                logoCell.PaddingTop = 30f;
                logoCell.PaddingLeft = 0f;
                headerTable.AddCell(logoCell);
            }
            else
            {
                throw new FileNotFoundException("Logo file not found at: " + logoPath);
            }
            document.Add(headerTable);

            var detailsFonts = FontFactory.GetFont(FontFactory.HELVETICA_BOLD, 10);
            var detailsFont = FontFactory.GetFont(FontFactory.HELVETICA, 10);
            PdfPTable detailsTable = new PdfPTable(1);
            detailsTable.WidthPercentage = 100;
            detailsTable.AddCell(new PdfPCell(new Paragraph($"{dbChild.Name}", detailsFonts))
            {
                Border = PdfPCell.NO_BORDER,
                PaddingLeft = 23f,
                PaddingTop = 0f
            });
            detailsTable.AddCell(new PdfPCell(new Paragraph($"{dbChild.FatherName}", detailsFont))
            {
                Border = PdfPCell.NO_BORDER,
                PaddingLeft = 23f
            });
            detailsTable.AddCell(new PdfPCell(new Paragraph($"DOB: {dbChild.DOB:dd-MMM-yyyy}", detailsFont))
            {
                Border = PdfPCell.NO_BORDER,
                PaddingLeft = 23f
            });
            detailsTable.AddCell(new PdfPCell(new Paragraph($"Passport/ID: {dbChild.CNIC}", detailsFont))
            {
                Border = PdfPCell.NO_BORDER,
                PaddingLeft = 23f
            });
            detailsTable.AddCell(new PdfPCell(new Paragraph($"MR # {MrNumber(dbChild.Id)}", detailsFonts))
            {
                Border = PdfPCell.NO_BORDER,
                PaddingLeft = 45f,
                PaddingBottom = 6f,
                PaddingTop = 6f
            });

            document.Add(detailsTable);

            var baseUrl = "https://myapi.vaccinationcentre.com/api";
            // Dr. Salman (Doctor.Id == 1) verifies patients on vaccinepk.com/verify instead of
            // the built-in HTML landing page.
            var qrCodeUrl = VerifyQrUrl(dbChild.Clinic.Doctor, "vaccination", $"{baseUrl}/Child/PID/{childId}");

            using (QRCodeGenerator qrGenerator = new QRCodeGenerator())
            using (QRCodeData qrCodeData = qrGenerator.CreateQrCode(qrCodeUrl, QRCodeGenerator.ECCLevel.Q))
            {
                var qrCode = new BitmapByteQRCode(qrCodeData);
                byte[] qrCodeImage = qrCode.GetGraphic(18);

                using (MemoryStream ms = new MemoryStream(qrCodeImage))
                {
                    var pdfQrCode = VectorQrImage(writer, qrCodeData, 60f);
                    const float qrBaseSize = 60f;
                    const float qrScale = 1.10f;
                    const float qrRightPadding = 35f;
                    const float qrBottomPadding = 25f;
                    const float qrMoveUp = 30f;

                    pdfQrCode.ScaleAbsolute(qrBaseSize * qrScale, qrBaseSize * qrScale);
                    float qrCodeXPosition = document.PageSize.Width - pdfQrCode.ScaledWidth - qrRightPadding;
                    float qrCodeYPosition = qrBottomPadding + qrMoveUp;
                    pdfQrCode.SetAbsolutePosition(qrCodeXPosition, qrCodeYPosition);
                    writer.DirectContent.AddImage(pdfQrCode);
                }
            }

            Font footerFont = FontFactory.GetFont(FontFactory.HELVETICA_BOLD, 10);

            Paragraph footerText1 = new Paragraph($"{dbChild.Clinic.Name} ({dbChild.Clinic.RegNo})", footerFont)
            {
                IndentationLeft = 20f
            };
            document.Add(footerText1);

            document.Close();
            output.Seek(0, SeekOrigin.Begin);
            return output;
        }

        [HttpGet("Travel-PDF-Download-verify/{childId}")]
        public IActionResult GenerateTravelPdf(int childId, bool includeFuture = true)
        {
            var output = CreateTravelPdf(childId, includeFuture);
            if (output == null)
            {
                return null;
            }

            var childDetails = _db.Childs.Where(x => x.Id == childId).FirstOrDefault();
            var fileName = TravelPdfFileName(childDetails, includeFuture);
            Response.Headers.Add("Content-Disposition", $"inline; filename=\"{fileName}\"");
            return File(output.ToArray(), "application/pdf");
        }

        [HttpGet("Travel-PDF-Download-Verification/{childId}")]
        public IActionResult GenerateTravelVerificationPdf(int childId)
        {
            var output = CreateTravelPdf(childId);
            if (output == null)
            {
                return null;
            }

            var fileName = $"Immunization-Record.pdf";
            Response.Headers.Add("X-Frame-Options", "ALLOWALL");
            Response.Headers.Add("Content-Disposition", $"inline; filename={fileName}");

            return File(output.ToArray(), "application/pdf");
        }

        [Owns(OwnerKind.Doctor, "doctorId")]
        // Combined "Route/Site" display for certificates. Collapses when the route is single-site
        // (Oral/Intranasal) or when site == route → prints one value, not the doubled form.
        //   IM + "R Thigh" -> "IM / R Thigh";  Oral -> "Oral";  ID + "L Arm" -> "ID / L Arm".
        private string RouteSiteDisplay(string? route, string? site)
        {
            var r = (route ?? "").Trim();
            var s = (site ?? "").Trim();
            if (string.IsNullOrEmpty(r) && string.IsNullOrEmpty(s)) return "-";
            if (string.IsNullOrEmpty(s)) return r;
            if (string.IsNullOrEmpty(r)) return s;
            if (string.Equals(r, s, StringComparison.OrdinalIgnoreCase)) return r;   // e.g. Oral/Oral
            return $"{r} / {s}";
        }

        private string GetYearOrMonthFromDays(int days)
        {
            // Use same age map as GetYearOrMonthFromDaysSchedule for consistency
            var ageMap = new Dictionary<int, string>
            {
                { 0, "At Birth" },
                { 365, "1 Year" },
                { 730, "2 Years" },
                { 1095, "3 Years" },
                { 1460, "4 Years" },
                { 1825, "5 Years" },
                { 2190, "6 Years" },
                { 2555, "7 Years" },
                { 2920, "8 Years" },
                { 3285, "9 Years" },
                { 3650, "10 Years" },
                { 4015, "11 Years" },
                { 4380, "12 Years" },
                { 4745, "13 Years" },
                { 5110, "14 Years" },
                { 5475, "15 Years" },
                { 5840, "16 Years" },
                { 6205, "17 Years" },
                { 6570, "18 Years" },
                { 6935, "19 Years" },
                { 7300, "20 Years" },
                { 7665, "21 Years" },
                { 8030, "22 Years" },
                { 8395, "23 Years" },
                { 8760, "24 Years" },
                { 9125, "25 Years" },
                { 30000, "Life Time" }
            };
            
            // Check if exact match exists
            if (ageMap.ContainsKey(days))
                return ageMap[days];
            
            // Fallback to calculation for other values
            if (days % 365 == 0)
                return $"{days / 365} Years";
            else if (days % 30 == 0)
                return $"{days / 30} Months";
            else
                return $"{days} Days";
        }
        
        // ---- IBM Plex fonts for the Travel immunization certificate ----
        // Loaded once per process and embedded into the PDF (BaseFont.EMBEDDED) so the
        // certificate renders identically regardless of the server's installed fonts.
        // Falls back to Helvetica if a .ttf is somehow missing at runtime.
        private static readonly object _plexLock = new object();
        private static BaseFont _plexSans, _plexSansBold, _plexCond, _plexCondBold;
        private static bool _plexLoaded;

        private static void EnsurePlexFonts()
        {
            if (_plexLoaded) return;
            lock (_plexLock)
            {
                if (_plexLoaded) return;
                string dir = Path.Combine(Directory.GetCurrentDirectory(), "Resources", "Fonts");
                BaseFont Load(string file, string helveticaFallback)
                {
                    try
                    {
                        string path = Path.Combine(dir, file);
                        if (System.IO.File.Exists(path))
                            return BaseFont.CreateFont(path, BaseFont.IDENTITY_H, BaseFont.EMBEDDED);
                    }
                    catch { /* fall through to Helvetica */ }
                    return BaseFont.CreateFont(helveticaFallback, BaseFont.CP1252, BaseFont.NOT_EMBEDDED);
                }
                _plexSans     = Load("IBMPlexSans-Regular.ttf", BaseFont.HELVETICA);
                _plexSansBold = Load("IBMPlexSans-Bold.ttf", BaseFont.HELVETICA_BOLD);
                _plexCond     = Load("IBMPlexSansCondensed-Regular.ttf", BaseFont.HELVETICA);
                _plexCondBold = Load("IBMPlexSansCondensed-Bold.ttf", BaseFont.HELVETICA_BOLD);
                _plexLoaded = true;
            }
        }

        // Plain Helvetica metrics (standard-14, never embedded) purely for measuring whether a
        // string fits a column width in one line. Kept separate from _plexCond since the
        // schedule/custom PDF tables use FontFactory Helvetica, not the Plex fonts above.
        private static readonly BaseFont _helveticaMetrics =
            BaseFont.CreateFont(BaseFont.HELVETICA, BaseFont.CP1252, BaseFont.NOT_EMBEDDED);

        // Returns fontSize, or one point smaller (down to a floor) if text would not fit
        // maxWidth at fontSize — so a cell's content shrinks to stay on one line instead of
        // wrapping to two.
        private static float ShrinkToFit(string text, float fontSize, float maxWidth, float floor = 6f)
        {
            float size = fontSize;
            while (size > floor && _helveticaMetrics.GetWidthPoint(text ?? "", size) > maxWidth)
                size -= 0.5f;
            return size;
        }

        private static Font PlexSans(float size, bool bold = false) =>
            new Font(bold ? _plexSansBold : _plexSans, size);
        // Certificate row order: doses of the same vaccine stay together (DoseOrder 1,2,3...),
        // vaccines are ordered by their earliest date column (given date, else due date).
        private static List<Schedule> OrderForCertificate(List<Schedule> rows)
        {
            DateTime RowDate(Schedule s) => s.GivenDate.HasValue && s.GivenDate.Value != DateTime.MinValue ? s.GivenDate.Value : s.Date;
            return rows
                .GroupBy(s => s.Dose?.VaccineId ?? -s.Id)
                .OrderBy(g => g.Min(RowDate))
                .SelectMany(g => g
                    .OrderBy(s => s.Dose?.DoseOrder ?? int.MaxValue)
                    .ThenBy(RowDate)
                    .ThenBy(s => s.Id))
                .ToList();
        }

        private static Font PlexCond(float size, bool bold = false) =>
            new Font(bold ? _plexCondBold : _plexCond, size);

        private MemoryStream CreateTravelPdf(int childId, bool includeFuture = true)
        {
            EnsurePlexFonts();
            var childDetails = _db.Childs
                .Include(c => c.User)
                .Include(c => c.Clinic)
                .ThenInclude(clinic => clinic.Doctor)
                .FirstOrDefault(c => c.Id == childId);

            if (childDetails == null)
            {
                return null;
            }
            string patientName = childDetails.Name;
            string relation = childDetails.FatherName;
            DateTime dob = childDetails.DOB;
            string passport = childDetails.CNIC;
            string city = childDetails.City;
            string Nationality = childDetails.Nationality;
            // MR number is unchanged from the existing pipeline: {year}-{childId}, kept in
            // lockstep with the footer and the QR payload so all three always agree.
            string mrNumber = MrNumber(childId);
            string clinicName = childDetails.Clinic.Name;
            string clinicRegNo = childDetails.Clinic.RegNo;
            string doctorDetails = childDetails.Clinic.Doctor.DisplayName;
            string additionalInfo = childDetails.Clinic.Doctor.AdditionalInfo;
            string clinicAddress = childDetails.Clinic.Address;
            string clinicPhoneNumber = childDetails.Clinic.PhoneNumber;
            var output = new MemoryStream();
            // A5 portrait mediabox + /Rotate 90 (via PageSize.A5.Rotate()); uniform 18pt (0.25in) margins.
            using (var document = new Document(PageSize.A5.Rotate(), 18f, 18f, 18f, 18f))
            {
                PdfWriter writer = PdfWriter.GetInstance(document, output);
                writer.PageEvent = new FooterPageEvent(_db, childId);
                document.Open();

                // Build the verification QR up front so it can sit in the header, beside the logo.
                // Payload is UNCHANGED from the existing pipeline.
                Image qrImage = null;
                var baseUrl = "https://myapi.vaccinationcentre.com/api";
                var qrCodeUrl = VerifyQrUrl(childDetails.Clinic.Doctor, "vaccination", $"{baseUrl}/Child/Travel-PDF-Download/{childId}");
                using (QRCodeGenerator qrGenerator = new QRCodeGenerator())
                using (QRCodeData qrCodeData = qrGenerator.CreateQrCode(qrCodeUrl, QRCodeGenerator.ECCLevel.Q))
                {
                    qrImage = VectorQrImage(writer, qrCodeData, 52f);
                }

                // Header: [doctor info | QR + MR No | clinic logo], the logo wide enough
                // for the "Vaccine.pk" wordmark used across the app.
                var headerTable = new PdfPTable(3);
                headerTable.WidthPercentage = 100;
                headerTable.SetWidths(new float[] { 2.7f, 1.7f, 1.8f });
                headerTable.SpacingAfter = 3f;

                PdfPCell headerCell = new PdfPCell();
                headerCell.Border = PdfPCell.NO_BORDER;
                headerCell.Padding = 0f;
                headerCell.AddElement(new Paragraph(doctorDetails, PlexSans(10, bold: true)) { SpacingAfter = 1f });
                headerCell.AddElement(new Paragraph(additionalInfo, PlexSans(6)) { SpacingAfter = 1f });
                // Clinic line: bold clinic name + regular (RegNo), pulled from the clinic profile.
                var clinicLine = new Paragraph { SpacingAfter = 0f };
                clinicLine.Add(new Chunk(clinicName + " ", PlexSans(8, bold: true)));
                if (!string.IsNullOrWhiteSpace(clinicRegNo))
                    clinicLine.Add(new Chunk($"({clinicRegNo})", PlexSans(8)));
                headerCell.AddElement(clinicLine);
                headerTable.AddCell(headerCell);

                // QR with "MR No" centered under it (text midpoint aligns with the QR midpoint,
                // extending symmetrically past the QR edges).
                PdfPCell qrCell = new PdfPCell
                {
                    Border = PdfPCell.NO_BORDER,
                    HorizontalAlignment = Element.ALIGN_CENTER,
                    VerticalAlignment = Element.ALIGN_TOP,
                    Padding = 0f,
                    PaddingTop = 2f,
                    NoWrap = true,
                };
                qrCell.AddElement(new Paragraph(new Chunk(qrImage, 0, 0)) { Alignment = Element.ALIGN_CENTER });
                qrCell.AddElement(new Paragraph($"MR No: {mrNumber}", PlexSans(7, bold: true)) { Alignment = Element.ALIGN_CENTER, SpacingBefore = 3f });
                headerTable.AddCell(qrCell);

                // Logo: the clinic's uploaded monogram (contains the "Vaccine.pk" wordmark),
                // same source the regular schedule PDF uses. Falls back to the bundled logo.
                Image logo = null;
                string monogramPath = !string.IsNullOrWhiteSpace(childDetails.Clinic?.MonogramImage)
                    ? Path.Combine(_host.ContentRootPath, childDetails.Clinic.MonogramImage) : null;
                if (monogramPath != null && System.IO.File.Exists(monogramPath))
                {
                    logo = LoadOpaqueLogo(monogramPath);
                    if (IsVaccinePkLogo(Image.GetInstance(monogramPath))) logo = VectorVaccinePkLogo(writer, 130f);
                }
                else
                {
                    string fallbackLogo = Path.Combine(Directory.GetCurrentDirectory(), "Resources", "Images", "Vaccine.pdflogo.png");
                    if (System.IO.File.Exists(fallbackLogo)) logo = LoadOpaqueLogo(fallbackLogo);
                }
                if (logo != null)
                {
                    logo.ScaleToFit(130f, 46f);
                    headerTable.AddCell(new PdfPCell(logo, false)
                    {
                        Border = PdfPCell.NO_BORDER,
                        HorizontalAlignment = Element.ALIGN_RIGHT,
                        VerticalAlignment = Element.ALIGN_TOP,
                        PaddingLeft = 4f,
                        PaddingRight = 0f,
                        PaddingTop = 2f,
                    });
                }
                else
                {
                    headerTable.AddCell(new PdfPCell(new Phrase(" ")) { Border = PdfPCell.NO_BORDER });
                }

                // Header wrapper: no frame (a grey outline looked unacceptable in print).
                var headerWrapper = new PdfPTable(1) { WidthPercentage = 100, SpacingAfter = 2f };
                var headerBox = new PdfPCell(headerTable)
                {
                    Border = PdfPCell.NO_BORDER,
                    Padding = 4f,
                };
                headerWrapper.AddCell(headerBox);
                document.Add(headerWrapper);

                var title = new Paragraph("IMMUNIZATION RECORD", PlexSans(10, bold: true));
                title.Alignment = Element.ALIGN_CENTER;
                title.SpacingBefore = 0f;
                title.SpacingAfter = 2f;
                document.Add(title);
                var patientTable = new PdfPTable(4) { WidthPercentage = 100 };
                var patientTableWidths = new float[] { 1.5f, 2.5f, 1.5f, 2.5f };
                patientTable.SetWidths(patientTableWidths);
                patientTable.SpacingAfter = 3f;
                patientTable.DefaultCell.BorderColor = BaseColor.LightGray;
                patientTable.DefaultCell.BorderWidth = 0.5f;
                var cellFontBold = PlexSans(10, bold: true);
                var cellFontNormal = PlexSans(10);
                // Single en-dash for any empty patient field.
                string V(string s) => string.IsNullOrWhiteSpace(s) ? "–" : s;
                patientTable.AddCell(CreateCell("Name:", cellFontBold, new BaseColor(205, 205, 205)));
                patientTable.AddCell(CreateCell(V(patientName), cellFontNormal, BaseColor.White));
                patientTable.AddCell(CreateCell("S/D/W/o:", cellFontBold, new BaseColor(205, 205, 205)));
                patientTable.AddCell(CreateCell(V(relation), cellFontNormal, BaseColor.White));
                patientTable.AddCell(CreateCell("Date of Birth:", cellFontBold, new BaseColor(205, 205, 205)));
                patientTable.AddCell(CreateCell(dob.ToString("dd/MM/yyyy"), cellFontNormal, BaseColor.White));
                // No passport/CNIC on file -> show the parent's phone number instead of a blank dash.
                var idByPhone = string.IsNullOrWhiteSpace(passport);
                patientTable.AddCell(CreateCell(idByPhone ? "Phone:" : "Passport/CNIC No:", cellFontBold, new BaseColor(205, 205, 205)));
                patientTable.AddCell(CreateCell(V(idByPhone ? childDetails.User?.MobileNumber : passport), cellFontNormal, BaseColor.White));
                patientTable.AddCell(CreateCell("City:", cellFontBold, new BaseColor(205, 205, 205)));
                // City renders uppercase at the display layer only; stored value is untouched.
                patientTable.AddCell(CreateCell(string.IsNullOrWhiteSpace(city) ? "–" : city.ToUpper(), cellFontNormal, BaseColor.White));
                patientTable.AddCell(CreateCell("Nationality:", cellFontBold, new BaseColor(205, 205, 205)));
                patientTable.AddCell(CreateCell(V(Nationality), cellFontNormal, BaseColor.White));
                // MR No now lives under the QR (header), not here.
                document.Add(new Paragraph(" ", PlexSans(10)) { SpacingBefore = -10f });
                document.Add(patientTable);

                PdfPCell CreateCell(string text, Font font, BaseColor backgroundColor)
                {
                    var cell = new PdfPCell(new Phrase(text, font))
                    {
                        BackgroundColor = backgroundColor,
                        BorderColor = BaseColor.LightGray,
                        BorderWidth = 0.5f,
                        PaddingTop = 2f,
                        PaddingBottom = 2f
                    };
                    return cell;
                }

                // 8 columns: Route/Site inserted after Batch/Lot. Condensed font (Plex Sans Condensed).
                var vaccineTable = new PdfPTable(8) { WidthPercentage = 100 };
                vaccineTable.SetWidths(new float[] { 1.2f, 1f, 1.4f, 0.9f, 1.1f, 1f, 0.9f, 0.9f });
                vaccineTable.DefaultCell.Border = PdfPCell.NO_BORDER;

                var child = _db.Childs
                    .Include(x => x.Schedules.Where(s => s.IsSkip != true)) // Exclude skipped schedules
                        .ThenInclude(s => s.Dose)
                    .Include(x => x.Schedules.Where(s => s.IsSkip != true))
                        .ThenInclude(s => s.Brand)
                    .FirstOrDefault(c => c.Id == childId);
                if (child == null)
                {
                    return null;
                }
                var dbSchedules = child.Schedules.ToList();
                // Optionally hide not-yet-administered ("future"/due) doses. "Given" means what the row
                // itself prints as given (it has a GivenDate), so a done dose with no date can't show as "Pending".
                if (!includeFuture)
                    dbSchedules = dbSchedules.Where(s => s.IsDone == true && s.GivenDate.HasValue && s.GivenDate.Value != DateTime.MinValue).ToList();
                dbSchedules = OrderForCertificate(dbSchedules);
                // Font tier by row count:
                //   <=3  -> 9pt   (few rows, larger & more legible)
                //   4-12 -> 7.2pt (normal)
                //   >12  -> 6pt   (dense, so up to ~15 fit one A5 page clear of the footer)
                int rowCount = dbSchedules.Count;
                bool dense = rowCount > 12;
                float bodyFs = rowCount <= 3 ? 9f : (dense ? 6f : 7.2f);
                float headFs = bodyFs;
                float shrinkFs = bodyFs - 1.2f;     // per-cell shrink when content would wrap
                float padTop = dense ? 1f : 2f;
                float padBot = dense ? 1.5f : 3f;
                float headPad = dense ? 2f : 3f;
                var labelGray = new BaseColor(205, 205, 205);

                // Per-column inner widths (pt) so we can detect cell text that would wrap to 2 lines.
                float tableW = document.PageSize.Width - document.LeftMargin - document.RightMargin;
                float[] colRatios = { 1.2f, 1f, 1.4f, 0.9f, 1.1f, 1f, 0.9f, 0.9f };
                float ratioSum = 0f; foreach (var r in colRatios) ratioSum += r;
                float cellPadX = 4f; // ~2pt left + 2pt right breathing room
                float[] colInner = new float[colRatios.Length];
                for (int i = 0; i < colRatios.Length; i++) colInner[i] = tableW * colRatios[i] / ratioSum - cellPadX;

                // Pick a font for a cell: shrink one step if the text would exceed one line.
                Font FitFont(string text, int col)
                {
                    float w = _plexCond.GetWidthPoint(text ?? "", bodyFs);
                    return w > colInner[col] ? PlexCond(shrinkFs) : PlexCond(bodyFs);
                }

                string[] headers = { "Vaccine", "Brand", "Manufacturer", "Batch/Lot", "Route/Site", "Date Given", "Expiry", "Validity" };
                void AddVaccineTableHeader(PdfPTable table)
                {
                    foreach (string header in headers)
                    {
                        table.AddCell(new PdfPCell(new Phrase(header, PlexCond(headFs, bold: true)))
                        {
                            BackgroundColor = labelGray,
                            BorderColor = BaseColor.LightGray,
                            BorderWidth = 0.5f,
                            HorizontalAlignment = header == "Vaccine" ? PdfPCell.ALIGN_LEFT : PdfPCell.ALIGN_CENTER,
                            PaddingTop = headPad,
                            PaddingBottom = headPad,
                            Border = Rectangle.BOX
                        });
                    }
                }
                AddVaccineTableHeader(vaccineTable);

                // En-dash for any missing value.
                const string DASH = "–";
                foreach (var schedule in dbSchedules)
                {
                    string vaccineName = string.IsNullOrWhiteSpace(schedule.Dose?.Name) ? DASH : CertificateDoseName(schedule.Dose.Name);
                    bool isGiven = schedule.GivenDate.HasValue && schedule.GivenDate.Value != DateTime.MinValue;
                    // Not-yet-given doses (including an infinite dose's auto-created next
                    // occurrence) must never look administered — no brand/batch, and the date
                    // column shows the real due date, not a given date.
                    string brand = !isGiven ? "Pending" : (string.IsNullOrWhiteSpace(schedule.Brand?.Name) ? DASH : schedule.Brand.Name);
                    string manufacturer = !isGiven ? DASH : (!string.IsNullOrWhiteSpace(schedule.Manufacturer) ? schedule.Manufacturer : (string.IsNullOrWhiteSpace(schedule.Brand?.Manufacturer) ? DASH : schedule.Brand.Manufacturer));
                    // Lot/Expiry come from the dose's own stored snapshot, never from a brand-wide newest-bill lookup.
                    string batchLot = !isGiven ? DASH : (string.IsNullOrWhiteSpace(schedule.Lot) ? DASH : schedule.Lot);
                    // Route/Site: "Route / Site", each part omitted if empty; en-dash if both empty.
                    string routeSite;
                    {
                        var parts = new List<string>();
                        if (!string.IsNullOrWhiteSpace(schedule.Route)) parts.Add(schedule.Route.Trim());
                        if (!string.IsNullOrWhiteSpace(schedule.Site)) parts.Add(schedule.Site.Trim());
                        routeSite = !isGiven ? DASH : (parts.Count > 0 ? string.Join(" / ", parts) : DASH);
                    }
                    // Not-yet-given doses show the real due date, prefixed so it can never be
                    // mistaken for a given date; all other empty cells use the en-dash.
                    string dateGiven = isGiven ? schedule.GivenDate.Value.ToString("dd/MM/yyyy") : "Due: " + schedule.Date.ToString("dd/MM/yyyy");
                    string expiry = !isGiven ? DASH : (schedule.Expiry?.ToString("dd/MM/yyyy") ?? DASH);
                    // Validity only applies once a dose is given; otherwise en-dash like the other cells.
                    string validity = (isGiven && schedule.Validity != null) ? GetYearOrMonthFromDays((int)schedule.Validity) : DASH;

                    // Full grid on every cell. Any cell whose text would wrap to a 2nd line is
                    // shrunk one step (per-cell), so no row ever grows taller than one line.
                    PdfPCell Cell(string text, int col, int align)
                    {
                        return new PdfPCell(new Phrase(text, FitFont(text, col)))
                        {
                            Border = Rectangle.BOX,
                            HorizontalAlignment = align,
                            BorderColor = BaseColor.LightGray,
                            BorderWidth = 0.5f,
                            PaddingTop = padTop,
                            PaddingBottom = padBot,
                            NoWrap = true
                        };
                    }

                    vaccineTable.AddCell(Cell(vaccineName, 0, PdfPCell.ALIGN_LEFT));
                    vaccineTable.AddCell(Cell(brand, 1, PdfPCell.ALIGN_CENTER));
                    vaccineTable.AddCell(Cell(manufacturer, 2, PdfPCell.ALIGN_CENTER));
                    vaccineTable.AddCell(Cell(batchLot, 3, PdfPCell.ALIGN_CENTER));
                    vaccineTable.AddCell(Cell(routeSite, 4, PdfPCell.ALIGN_CENTER));
                    vaccineTable.AddCell(Cell(dateGiven, 5, PdfPCell.ALIGN_CENTER));
                    vaccineTable.AddCell(Cell(expiry, 6, PdfPCell.ALIGN_CENTER));
                    vaccineTable.AddCell(Cell(validity, 7, PdfPCell.ALIGN_CENTER));
                }
                document.Add(vaccineTable);
                if (rowCount == 0)
                    document.Add(new Paragraph("No vaccines have been administered yet.", PlexSans(8)) { Alignment = Element.ALIGN_CENTER, SpacingBefore = 8f });
                // QR is rendered in the header (beside the logo), so nothing further is drawn here.
                document.Close();
            }
            output.Seek(0, SeekOrigin.Begin);
            return output;
        }

        // Landscape-styled Custom schedule PDF: same visual style as CreateTravelPdf
        // (A5 rotated, Plex fonts, header box with QR + logo) but keeps the Custom
        // schedule's own data — Vaccine/Status/Date/Brand/Weight/Height/OFC-BMI —
        // instead of Travel's Brand/Manufacturer/Batch-Lot/Route-Site/Expiry/Validity.
        private MemoryStream CreateCustomLandscapePdf(int childId, bool includeFuture = true)
        {
            EnsurePlexFonts();
            var dbChild = _db.Childs
                .Include(x => x.User)
                .Include(x => x.Clinic)
                .ThenInclude(x => x.Doctor)
                .FirstOrDefault(x => x.Id == childId);
            if (dbChild == null)
            {
                return null;
            }

            string patientName = dbChild.Name;
            string relation = dbChild.FatherName;
            DateTime dob = dbChild.DOB;
            string passport = dbChild.CNIC;
            string city = dbChild.City;
            string Nationality = dbChild.Nationality;
            string mrNumber = MrNumber(childId);
            string clinicName = dbChild.Clinic.Name;
            string clinicRegNo = dbChild.Clinic.RegNo;
            string doctorDetails = dbChild.Clinic.Doctor.DisplayName;
            string additionalInfo = dbChild.Clinic.Doctor.AdditionalInfo;

            var output = new MemoryStream();
            using (var document = new Document(PageSize.A5.Rotate(), 18f, 18f, 18f, 18f))
            {
                PdfWriter writer = PdfWriter.GetInstance(document, output);
                writer.PageEvent = new FooterPageEvent(_db, childId);
                document.Open();

                Image qrImage = null;
                var baseUrl = "https://myapi.vaccinationcentre.com/api";
                var qrCodeUrl = VerifyQrUrl(dbChild.Clinic.Doctor, "vaccination", $"{baseUrl}/Child/{childId}/Download-Custom-PDF");
                using (QRCodeGenerator qrGenerator = new QRCodeGenerator())
                using (QRCodeData qrCodeData = qrGenerator.CreateQrCode(qrCodeUrl, QRCodeGenerator.ECCLevel.Q))
                {
                    qrImage = VectorQrImage(writer, qrCodeData, 52f);
                }

                var headerTable = new PdfPTable(3);
                headerTable.WidthPercentage = 100;
                headerTable.SetWidths(new float[] { 2.7f, 1.7f, 1.8f });
                headerTable.SpacingAfter = 3f;

                PdfPCell headerCell = new PdfPCell();
                headerCell.Border = PdfPCell.NO_BORDER;
                headerCell.Padding = 0f;
                headerCell.AddElement(new Paragraph(doctorDetails, PlexSans(10, bold: true)) { SpacingAfter = 1f });
                headerCell.AddElement(new Paragraph(additionalInfo, PlexSans(6)) { SpacingAfter = 1f });
                var clinicLine = new Paragraph { SpacingAfter = 0f };
                clinicLine.Add(new Chunk(clinicName + " ", PlexSans(8, bold: true)));
                if (!string.IsNullOrWhiteSpace(clinicRegNo))
                    clinicLine.Add(new Chunk($"({clinicRegNo})", PlexSans(8)));
                headerCell.AddElement(clinicLine);
                headerTable.AddCell(headerCell);

                PdfPCell qrCell = new PdfPCell
                {
                    Border = PdfPCell.NO_BORDER,
                    HorizontalAlignment = Element.ALIGN_CENTER,
                    VerticalAlignment = Element.ALIGN_TOP,
                    Padding = 0f,
                    PaddingTop = 2f,
                    NoWrap = true,
                };
                qrCell.AddElement(new Paragraph(new Chunk(qrImage, 0, 0)) { Alignment = Element.ALIGN_CENTER });
                qrCell.AddElement(new Paragraph($"MR No: {mrNumber}", PlexSans(7, bold: true)) { Alignment = Element.ALIGN_CENTER, SpacingBefore = 3f });
                headerTable.AddCell(qrCell);

                Image logo = null;
                string monogramPath = !string.IsNullOrWhiteSpace(dbChild.Clinic?.MonogramImage)
                    ? Path.Combine(_host.ContentRootPath, dbChild.Clinic.MonogramImage) : null;
                if (monogramPath != null && System.IO.File.Exists(monogramPath))
                {
                    logo = LoadOpaqueLogo(monogramPath);
                    if (IsVaccinePkLogo(Image.GetInstance(monogramPath))) logo = VectorVaccinePkLogo(writer, 130f);
                }
                else
                {
                    string fallbackLogo = Path.Combine(Directory.GetCurrentDirectory(), "Resources", "Images", "Vaccine.pdflogo.png");
                    if (System.IO.File.Exists(fallbackLogo)) logo = LoadOpaqueLogo(fallbackLogo);
                }
                if (logo != null)
                {
                    logo.ScaleToFit(130f, 46f);
                    headerTable.AddCell(new PdfPCell(logo, false)
                    {
                        Border = PdfPCell.NO_BORDER,
                        HorizontalAlignment = Element.ALIGN_RIGHT,
                        VerticalAlignment = Element.ALIGN_TOP,
                        PaddingLeft = 4f,
                        PaddingRight = 0f,
                        PaddingTop = 2f,
                    });
                }
                else
                {
                    headerTable.AddCell(new PdfPCell(new Phrase(" ")) { Border = PdfPCell.NO_BORDER });
                }

                var headerWrapper = new PdfPTable(1) { WidthPercentage = 100, SpacingAfter = 2f };
                var headerBox = new PdfPCell(headerTable)
                {
                    Border = PdfPCell.NO_BORDER,
                    Padding = 4f,
                };
                headerWrapper.AddCell(headerBox);
                document.Add(headerWrapper);

                var title = new Paragraph("IMMUNIZATION RECORD", PlexSans(10, bold: true));
                title.Alignment = Element.ALIGN_CENTER;
                title.SpacingBefore = 0f;
                title.SpacingAfter = 2f;
                document.Add(title);

                var patientTable = new PdfPTable(4) { WidthPercentage = 100 };
                patientTable.SetWidths(new float[] { 1.5f, 2.5f, 1.5f, 2.5f });
                patientTable.SpacingAfter = 3f;
                patientTable.DefaultCell.BorderColor = BaseColor.LightGray;
                patientTable.DefaultCell.BorderWidth = 0.5f;
                var cellFontBold = PlexSans(10, bold: true);
                var cellFontNormal = PlexSans(10);
                string V(string s) => string.IsNullOrWhiteSpace(s) ? "–" : s;
                PdfPCell CreateCell(string text, Font font, BaseColor backgroundColor)
                {
                    return new PdfPCell(new Phrase(text, font))
                    {
                        BackgroundColor = backgroundColor,
                        BorderColor = BaseColor.LightGray,
                        BorderWidth = 0.5f,
                        PaddingTop = 2f,
                        PaddingBottom = 2f
                    };
                }
                var labelGray = new BaseColor(205, 205, 205);
                patientTable.AddCell(CreateCell("Name:", cellFontBold, labelGray));
                patientTable.AddCell(CreateCell(V(patientName), cellFontNormal, BaseColor.White));
                patientTable.AddCell(CreateCell("S/D/W/o:", cellFontBold, labelGray));
                patientTable.AddCell(CreateCell(V(relation), cellFontNormal, BaseColor.White));
                patientTable.AddCell(CreateCell("Date of Birth:", cellFontBold, labelGray));
                patientTable.AddCell(CreateCell(dob.ToString("dd/MM/yyyy"), cellFontNormal, BaseColor.White));
                var idByPhone = string.IsNullOrWhiteSpace(passport);
                patientTable.AddCell(CreateCell(idByPhone ? "Phone:" : "Passport/CNIC No:", cellFontBold, labelGray));
                patientTable.AddCell(CreateCell(V(idByPhone ? dbChild.User?.MobileNumber : passport), cellFontNormal, BaseColor.White));
                patientTable.AddCell(CreateCell("City:", cellFontBold, labelGray));
                patientTable.AddCell(CreateCell(string.IsNullOrWhiteSpace(city) ? "–" : city.ToUpper(), cellFontNormal, BaseColor.White));
                patientTable.AddCell(CreateCell("Nationality:", cellFontBold, labelGray));
                patientTable.AddCell(CreateCell(V(Nationality), cellFontNormal, BaseColor.White));
                document.Add(new Paragraph(" ", PlexSans(10)) { SpacingBefore = -10f });
                document.Add(patientTable);

                // Vaccine table: identical columns/data-sourcing to CreateTravelPdf
                // (Vaccine/Brand/Manufacturer/Batch-Lot/Route-Site/Date Given/Expiry/Validity),
                // applied to this (Custom-type) child's own schedules.
                var child = _db.Childs
                    .Include(x => x.Schedules.Where(s => s.IsSkip != true))
                        .ThenInclude(s => s.Dose)
                            .ThenInclude(d => d.Vaccine)
                    .Include(x => x.Schedules.Where(s => s.IsSkip != true))
                        .ThenInclude(s => s.Brand)
                    .FirstOrDefault(c => c.Id == childId);
                if (child == null)
                {
                    return null;
                }
                var dbSchedules = child.Schedules.ToList();
                if (!includeFuture)
                    dbSchedules = dbSchedules.Where(s => s.IsDone == true && s.GivenDate.HasValue && s.GivenDate.Value != DateTime.MinValue).ToList();
                dbSchedules = OrderForCertificate(dbSchedules);
                var vaccineTable = new PdfPTable(8) { WidthPercentage = 100 };
                vaccineTable.SetWidths(new float[] { 1.2f, 1f, 1.4f, 0.9f, 1.1f, 1f, 0.9f, 0.9f });
                vaccineTable.DefaultCell.Border = PdfPCell.NO_BORDER;

                int rowCount = dbSchedules.Count;
                bool dense = rowCount > 12;
                float bodyFs = rowCount <= 3 ? 9f : (dense ? 6f : 7.2f);
                float headFs = bodyFs;
                float shrinkFs = bodyFs - 1.2f;
                float padTop = dense ? 1f : 2f;
                float padBot = dense ? 1.5f : 3f;
                float headPad = dense ? 2f : 3f;

                float tableW = document.PageSize.Width - document.LeftMargin - document.RightMargin;
                float[] colRatios = { 1.2f, 1f, 1.4f, 0.9f, 1.1f, 1f, 0.9f, 0.9f };
                float ratioSum = 0f; foreach (var r in colRatios) ratioSum += r;
                float cellPadX = 4f;
                float[] colInner = new float[colRatios.Length];
                for (int i = 0; i < colRatios.Length; i++) colInner[i] = tableW * colRatios[i] / ratioSum - cellPadX;

                Font FitFont(string text, int col)
                {
                    float w = _plexCond.GetWidthPoint(text ?? "", bodyFs);
                    return w > colInner[col] ? PlexCond(shrinkFs) : PlexCond(bodyFs);
                }

                string[] headers = { "Vaccine", "Brand", "Manufacturer", "Batch/Lot", "Route/Site", "Date Given", "Expiry", "Validity" };
                foreach (string header in headers)
                {
                    vaccineTable.AddCell(new PdfPCell(new Phrase(header, PlexCond(headFs, bold: true)))
                    {
                        BackgroundColor = labelGray,
                        BorderColor = BaseColor.LightGray,
                        BorderWidth = 0.5f,
                        HorizontalAlignment = header == "Vaccine" ? PdfPCell.ALIGN_LEFT : PdfPCell.ALIGN_CENTER,
                        PaddingTop = headPad,
                        PaddingBottom = headPad,
                        Border = Rectangle.BOX
                    });
                }

                const string DASH = "–";
                foreach (var schedule in dbSchedules)
                {
                    string vaccineName = string.IsNullOrWhiteSpace(schedule.Dose?.Name) ? DASH : CertificateDoseName(schedule.Dose.Name);
                    bool isGiven = schedule.GivenDate.HasValue && schedule.GivenDate.Value != DateTime.MinValue;
                    // Not-yet-given doses (including an infinite dose's auto-created next
                    // occurrence) must never look administered — no brand/batch, and the date
                    // column shows the real due date, not a given date.
                    string brand = !isGiven ? "Pending" : (string.IsNullOrWhiteSpace(schedule.Brand?.Name) ? DASH : schedule.Brand.Name);
                    string manufacturer = !isGiven ? DASH : (!string.IsNullOrWhiteSpace(schedule.Manufacturer) ? schedule.Manufacturer : (string.IsNullOrWhiteSpace(schedule.Brand?.Manufacturer) ? DASH : schedule.Brand.Manufacturer));
                    // Lot/Expiry come from the dose's own stored snapshot, never from a brand-wide newest-bill lookup.
                    string batchLot = !isGiven ? DASH : (string.IsNullOrWhiteSpace(schedule.Lot) ? DASH : schedule.Lot);
                    string routeSite;
                    {
                        var parts = new List<string>();
                        if (!string.IsNullOrWhiteSpace(schedule.Route)) parts.Add(schedule.Route.Trim());
                        if (!string.IsNullOrWhiteSpace(schedule.Site)) parts.Add(schedule.Site.Trim());
                        routeSite = !isGiven ? DASH : (parts.Count > 0 ? string.Join(" / ", parts) : DASH);
                    }
                    string dateGiven = isGiven ? schedule.GivenDate.Value.ToString("dd/MM/yyyy") : "Due: " + schedule.Date.ToString("dd/MM/yyyy");
                    string expiry = !isGiven ? DASH : (schedule.Expiry?.ToString("dd/MM/yyyy") ?? DASH);
                    int? validityDays = schedule.Validity ?? (schedule.Dose?.Vaccine != null ? schedule.Dose.Vaccine.Validity : (int?)null);
                    string validity = (isGiven && validityDays.HasValue && validityDays.Value > 0) ? GetYearOrMonthFromDays(validityDays.Value) : DASH;

                    PdfPCell Cell(string text, int col, int align)
                    {
                        return new PdfPCell(new Phrase(text, FitFont(text, col)))
                        {
                            Border = Rectangle.BOX,
                            HorizontalAlignment = align,
                            BorderColor = BaseColor.LightGray,
                            BorderWidth = 0.5f,
                            PaddingTop = padTop,
                            PaddingBottom = padBot,
                            NoWrap = true
                        };
                    }

                    vaccineTable.AddCell(Cell(vaccineName, 0, PdfPCell.ALIGN_LEFT));
                    vaccineTable.AddCell(Cell(brand, 1, PdfPCell.ALIGN_CENTER));
                    vaccineTable.AddCell(Cell(manufacturer, 2, PdfPCell.ALIGN_CENTER));
                    vaccineTable.AddCell(Cell(batchLot, 3, PdfPCell.ALIGN_CENTER));
                    vaccineTable.AddCell(Cell(routeSite, 4, PdfPCell.ALIGN_CENTER));
                    vaccineTable.AddCell(Cell(dateGiven, 5, PdfPCell.ALIGN_CENTER));
                    vaccineTable.AddCell(Cell(expiry, 6, PdfPCell.ALIGN_CENTER));
                    vaccineTable.AddCell(Cell(validity, 7, PdfPCell.ALIGN_CENTER));
                }
                document.Add(vaccineTable);
                document.Close();
            }
            output.Seek(0, SeekOrigin.Begin);
            return output;
        }

        // Draws a light-grey rounded rectangle around a cell — used for the header box.
        // QR drawn as vector squares (PDF template) instead of an embedded bitmap: printers can ink the white
        // pixels of a raster image, which prints as a grey box behind the QR. Vector prints crisp, no box.
        private static Image VectorQrImage(PdfWriter writer, QRCodeData data, float size)
        {
            var m = data.ModuleMatrix;
            int n = m.Count;
            float cell = size / n;
            var tpl = writer.DirectContent.CreateTemplate(size, size);
            tpl.SetColorFill(BaseColor.Black);
            for (int y = 0; y < n; y++)
            {
                int x = 0;
                while (x < n)
                {
                    if (!m[y][x]) { x++; continue; }
                    int start = x;
                    while (x < n && m[y][x]) x++;
                    // overlap by a hair so adjacent squares never show seams
                    tpl.Rectangle(start * cell, size - (y + 1) * cell, (x - start) * cell + 0.01f, cell + 0.01f);
                }
            }
            tpl.Fill();
            var img = Image.GetInstance(tpl);
            img.ScaleAbsolute(size, size);
            return img;
        }

        // Vaccine.pk logo traced to vector paths (889x340 source). Printers on the clinic floor render any
        // embedded bitmap with a grey box, so the standard logo is drawn as vector instead. Clinics with their
        // own uploaded logo keep the bitmap path (see LoadOpaqueLogo).
        private const string VaccinePkLogoRgbMd5 = "3e4e275d921ede289922fe79dd96d048";
        private const float VaccinePkLogoW = 889f, VaccinePkLogoH = 340f;
        private static readonly (int r, int g, int b, string path)[] VaccinePkLogoLayers =
        {
            (79, 176, 94, "M 116.7 254.3 C 115.4 253.1 116.0 249.2 117.6 248.6 C 119.6 247.8 137.4 247.8 139.4 248.6 C 140.4 249.0 141.0 250.4 141.0 252.1 L 141.0 255.0 L 129.2 255.0 C 122.7 255.0 117.0 254.7 116.7 254.3 Z M 117.0 244.5 C 116.4 243.7 116.0 242.3 116.2 241.3 C 116.5 239.7 117.9 239.5 128.8 239.2 L 141.0 238.9 L 141.0 241.9 C 141.0 245.6 139.9 246.0 128.0 246.0 C 120.7 246.0 117.9 245.6 117.0 244.5 Z M 117.2 235.1 C 116.4 234.7 116.0 233.2 116.2 231.9 C 116.5 229.5 116.6 229.5 128.5 229.5 L 140.5 229.5 L 140.5 232.5 L 140.5 235.5 L 129.5 235.8 C 123.5 235.9 117.9 235.6 117.2 235.1 Z M 117.2 225.1 C 116.4 224.7 116.0 223.2 116.2 221.9 C 116.5 219.5 116.6 219.5 128.5 219.5 L 140.5 219.5 L 140.5 222.5 L 140.5 225.5 L 129.5 225.8 C 123.5 225.9 117.9 225.6 117.2 225.1 Z M 116.7 190.8 C 116.3 173.7 116.5 165.3 117.2 164.9 C 120.7 162.7 136.7 163.3 139.0 165.6 C 139.5 166.1 140.2 177.6 140.6 191.2 L 141.3 216.0 L 129.3 216.0 L 117.3 216.0 L 116.7 190.8 Z"),
            (0, 109, 168, "M 102.5 332.0 C 62.7 323.9 33.5 302.7 17.6 270.5 C 8.0 251.1 5.5 238.7 5.5 210.0 C 5.5 184.1 8.2 168.4 16.5 145.3 C 25.7 120.1 45.0 88.0 70.3 56.1 C 81.3 42.3 118.8 4.0 121.4 4.0 C 124.2 4.0 123.2 6.0 117.2 12.9 C 103.8 28.1 81.4 57.4 69.0 75.8 C 34.5 127.2 17.8 175.4 21.9 211.5 C 25.6 244.1 50.2 277.6 82.4 294.1 C 91.7 298.8 92.5 300.1 88.2 302.5 C 86.7 303.4 86.3 303.9 87.3 303.6 C 88.3 303.3 91.6 302.7 94.6 302.4 C 101.1 301.6 101.7 302.9 96.8 307.2 L 93.5 310.1 L 99.4 307.1 C 108.7 302.2 111.4 303.2 106.5 309.6 C 102.8 314.4 103.4 314.6 108.9 310.6 C 116.1 305.3 117.7 306.1 114.5 313.7 C 112.3 319.0 113.3 318.8 117.0 313.0 C 121.6 305.8 123.0 306.3 123.0 315.2 L 123.1 322.5 L 125.7 316.2 C 128.7 308.8 130.4 308.5 133.0 314.9 C 134.9 319.8 136.0 318.8 136.0 311.9 C 136.0 306.5 137.9 306.9 142.1 312.9 C 143.9 315.7 145.5 317.8 145.7 317.7 C 145.8 317.5 145.3 315.2 144.5 312.5 C 143.7 309.9 143.0 307.3 143.0 306.8 C 143.0 305.2 146.7 306.0 148.5 308.0 C 149.5 309.1 150.8 310.0 151.4 310.0 C 152.0 310.0 151.9 309.5 151.2 308.8 C 149.6 307.2 149.7 305.0 151.4 305.0 C 152.1 305.0 155.3 306.1 158.5 307.5 C 165.3 310.6 166.3 310.3 161.5 306.6 C 158.0 303.9 156.8 301.0 159.2 301.0 C 159.9 301.1 163.4 301.7 167.0 302.5 C 174.3 304.0 175.5 303.9 171.0 302.0 C 166.7 300.2 167.1 297.6 171.9 296.2 C 174.0 295.5 176.5 295.0 177.4 295.0 C 178.3 295.0 179.0 294.4 179.0 293.6 C 179.0 292.9 181.8 290.3 185.2 287.9 C 193.7 282.1 208.7 267.0 214.0 259.1 C 230.0 235.2 235.4 207.6 228.9 182.0 C 224.0 162.7 216.0 149.6 187.4 113.9 C 162.7 83.0 146.0 59.4 146.0 55.3 C 146.0 52.3 148.8 54.5 154.2 61.8 C 160.1 69.8 168.3 79.2 197.9 111.8 C 242.2 160.6 252.0 179.1 252.0 213.8 C 252.0 235.5 248.6 250.9 239.9 268.5 C 223.0 302.8 193.8 324.0 152.5 332.0 C 138.5 334.6 115.6 334.7 102.5 332.0 Z M 112.4 292.5 C 111.4 288.6 112.6 287.1 117.0 286.4 L 121.0 285.7 L 121.0 276.4 L 121.0 267.0 L 128.5 267.0 L 136.0 267.0 L 136.0 276.3 L 136.0 285.6 L 140.2 286.6 C 144.3 287.4 144.5 287.7 144.5 291.0 L 144.5 294.5 L 128.8 294.8 L 113.1 295.1 L 112.4 292.5 Z M 104.4 262.6 C 103.3 259.7 104.5 257.5 107.3 257.2 L 110.0 256.9 L 110.0 209.6 C 110.0 158.0 109.7 160.6 115.8 159.4 L 119.0 158.8 L 119.0 148.3 L 119.0 137.9 L 121.9 136.9 L 124.8 135.9 L 125.4 112.2 C 126.1 88.1 126.8 84.0 130.1 84.0 C 131.7 84.0 131.8 85.8 131.3 109.9 L 130.7 135.7 L 133.6 137.1 C 136.5 138.5 136.5 138.6 136.8 148.5 L 137.1 158.5 L 142.1 160.7 L 147.0 162.9 L 147.0 200.8 C 147.0 221.6 147.3 242.8 147.6 247.8 C 148.2 256.2 148.5 256.9 150.6 257.4 C 152.5 257.9 153.0 258.7 153.0 261.0 L 153.0 264.0 L 129.0 264.0 C 109.0 264.0 104.8 263.8 104.4 262.6 Z M 142.0 212.0 L 142.0 167.1 L 138.9 165.5 C 134.6 163.2 127.0 162.6 121.3 163.9 L 116.3 165.1 L 115.7 179.3 C 115.3 187.1 115.0 207.8 115.0 225.2 L 115.0 257.0 L 128.5 257.0 L 142.0 257.0 L 142.0 212.0 Z M 132.0 150.1 C 132.0 143.0 131.8 142.1 130.0 141.5 C 125.1 139.9 124.0 141.5 124.0 150.1 L 124.0 158.0 L 128.0 158.0 L 132.0 158.0 L 132.0 150.1 Z"),
            (0, 0, 0, "M 756.0 195.7 L 756.0 152.3 L 762.4 151.2 C 788.4 146.4 802.8 151.4 810.4 167.9 C 813.8 175.4 813.4 192.5 809.7 200.5 C 806.2 208.1 802.8 211.6 796.5 214.6 C 789.9 217.7 777.6 217.9 771.2 215.0 L 767.0 213.1 L 767.0 226.0 L 767.0 239.0 L 761.5 239.0 L 756.0 239.0 L 756.0 195.7 Z M 727.1 216.9 C 718.8 213.5 721.3 201.0 730.3 201.0 C 734.8 201.0 738.4 204.8 738.4 209.5 C 738.4 215.4 732.6 219.2 727.1 216.9 Z M 376.7 215.8 C 365.4 212.6 359.8 198.1 365.5 186.9 C 369.9 178.5 388.1 173.8 401.4 177.7 C 403.1 178.2 403.2 177.8 402.6 172.9 C 401.1 161.9 396.3 158.4 384.1 159.4 C 379.9 159.7 375.3 160.2 373.9 160.6 C 371.5 161.1 371.2 160.9 370.6 157.0 C 369.7 151.5 369.9 151.4 378.2 150.0 C 397.0 146.8 409.5 152.0 412.9 164.5 C 413.5 166.9 414.0 178.0 414.0 191.6 L 414.0 214.8 L 411.2 215.4 C 405.9 216.6 380.6 217.0 376.7 215.8 Z M 448.6 215.0 C 433.5 209.1 426.2 189.8 431.9 171.0 C 436.0 157.6 447.4 149.0 461.1 149.0 C 466.5 149.0 476.0 150.8 477.4 152.1 C 479.0 153.5 476.0 162.2 474.1 161.5 C 464.4 157.8 454.1 159.0 448.5 164.6 C 440.0 173.1 440.1 194.5 448.7 202.2 C 453.6 206.7 464.7 208.3 473.3 205.9 C 478.0 204.6 477.8 204.5 478.6 210.2 L 479.2 214.7 L 474.7 215.9 C 467.5 217.7 454.3 217.2 448.6 215.0 Z M 505.4 214.1 C 494.5 208.9 488.9 199.0 488.7 184.5 C 488.5 161.3 502.4 147.4 523.9 149.3 C 534.0 150.2 537.1 151.6 536.3 154.8 C 534.6 161.9 534.7 161.9 528.9 160.4 C 519.2 157.9 512.5 159.3 506.9 164.9 C 500.2 171.6 498.7 187.1 503.8 197.0 C 508.6 206.5 513.8 208.0 534.0 205.8 C 536.1 205.5 536.5 206.0 537.1 209.5 C 537.5 211.7 537.5 213.9 537.0 214.3 C 535.6 215.9 528.6 217.0 520.0 217.0 C 512.7 217.0 510.7 216.6 505.4 214.1 Z M 669.6 215.0 C 663.3 212.5 656.8 206.1 653.8 199.6 C 650.3 191.8 650.5 174.7 654.1 167.0 C 659.9 154.6 667.8 149.5 681.0 149.5 C 690.4 149.5 695.2 151.3 700.1 156.7 C 705.1 162.0 708.0 171.0 708.0 181.0 L 708.0 186.0 L 686.1 186.0 C 672.3 186.0 663.9 186.4 663.5 187.0 C 663.1 187.6 663.6 190.4 664.4 193.3 C 666.1 199.2 670.6 204.1 675.9 205.9 C 680.6 207.4 691.7 207.3 697.3 205.6 L 701.9 204.2 L 702.6 208.5 C 702.9 210.9 702.9 213.3 702.6 213.8 C 700.4 217.3 677.6 218.1 669.6 215.0 Z M 307.9 209.2 C 298.2 187.8 277.0 133.3 277.0 129.8 C 277.0 129.3 280.0 129.0 283.7 129.2 C 290.1 129.5 290.4 129.6 291.3 132.5 C 299.4 157.8 316.0 201.4 317.1 200.3 C 318.3 198.9 328.4 172.4 336.1 150.2 L 343.5 129.0 L 349.7 129.0 C 353.2 129.0 356.0 129.4 356.0 129.8 C 356.0 132.9 333.3 191.7 325.9 207.8 L 322.1 216.0 L 316.5 216.0 L 310.9 216.0 L 307.9 209.2 Z M 551.0 183.5 L 551.0 151.0 L 556.5 151.0 L 562.0 151.0 L 562.0 183.5 L 562.0 216.0 L 556.5 216.0 L 551.0 216.0 L 551.0 183.5 Z M 582.2 184.3 L 582.5 152.5 L 588.0 151.2 C 591.0 150.5 598.9 149.8 605.5 149.7 C 617.2 149.5 617.6 149.6 623.0 152.6 C 627.5 155.2 629.0 156.8 631.5 161.5 L 634.5 167.4 L 634.8 191.7 L 635.2 216.0 L 629.1 216.0 L 623.0 216.0 L 623.0 193.8 C 622.9 162.0 621.6 159.7 603.7 160.2 L 594.5 160.5 L 594.2 188.2 L 594.0 216.0 L 588.0 216.0 L 582.0 216.0 L 582.2 184.3 Z M 830.0 168.1 L 830.0 120.3 L 833.8 119.6 C 841.7 118.3 841.0 115.6 841.0 148.0 C 841.0 164.9 841.4 177.0 841.9 177.0 C 842.4 177.0 848.4 171.1 855.2 163.9 L 867.6 150.9 L 874.0 151.2 L 880.4 151.5 L 867.2 165.7 L 854.0 179.9 L 860.9 186.8 C 867.6 193.6 883.0 213.2 883.0 215.1 C 883.0 215.6 880.1 216.0 876.7 216.0 L 870.3 216.0 L 863.7 207.1 C 857.5 198.9 843.9 185.0 841.9 185.0 C 841.4 185.0 841.0 192.0 841.0 200.5 L 841.0 216.0 L 835.5 216.0 L 830.0 216.0 L 830.0 168.1 Z M 402.2 206.3 C 402.7 206.1 403.0 201.7 403.0 196.5 L 403.0 187.1 L 399.5 186.4 C 393.0 185.2 382.3 186.4 379.3 188.6 C 371.4 194.5 374.5 205.0 384.8 207.1 C 388.4 207.8 400.7 207.3 402.2 206.3 Z M 792.9 204.1 C 801.6 197.9 803.7 178.2 796.7 167.9 C 792.8 162.1 787.8 160.0 778.0 160.0 C 773.3 160.0 768.9 160.4 768.2 160.8 C 767.3 161.5 767.0 166.4 767.2 182.1 L 767.5 202.5 L 772.0 204.8 C 778.1 208.0 787.9 207.6 792.9 204.1 Z M 695.5 173.3 C 693.9 164.8 689.3 159.9 682.2 159.2 C 673.4 158.4 667.3 163.0 664.4 172.6 L 663.1 177.0 L 679.7 177.0 L 696.2 177.0 L 695.5 173.3 Z M 551.7 137.0 C 547.0 133.3 548.9 124.6 554.5 123.9 C 564.9 122.5 567.7 136.6 557.5 138.6 C 555.3 139.0 553.7 138.6 551.7 137.0 Z"),
        };

        private static bool IsVaccinePkLogo(Image img)
        {
            try
            {
                if ((int)img.Width != 889 || (int)img.Height != 340 || img.Bpc != 8 || img.Colorspace != 3) return false;
                using (var md5 = System.Security.Cryptography.MD5.Create())
                    return BitConverter.ToString(md5.ComputeHash(RawImageBytes(img))).Replace("-", "").ToLowerInvariant() == VaccinePkLogoRgbMd5;
            }
            catch { return false; }
        }

        private static Image VectorVaccinePkLogo(PdfWriter writer, float width)
        {
            float height = width * VaccinePkLogoH / VaccinePkLogoW, k = width / VaccinePkLogoW;
            var t = writer.DirectContent.CreateTemplate(width, height);
            foreach (var layer in VaccinePkLogoLayers)
            {
                t.SetColorFill(new BaseColor(layer.r, layer.g, layer.b));
                var tok = layer.path.Split(' ');
                float F(int j) => float.Parse(tok[j], CultureInfo.InvariantCulture);
                for (int i = 0; i < tok.Length;)
                {
                    switch (tok[i])
                    {
                        case "M": t.MoveTo(F(i + 1) * k, height - F(i + 2) * k); i += 3; break;
                        case "L": t.LineTo(F(i + 1) * k, height - F(i + 2) * k); i += 3; break;
                        case "C": t.CurveTo(F(i + 1) * k, height - F(i + 2) * k, F(i + 3) * k, height - F(i + 4) * k, F(i + 5) * k, height - F(i + 6) * k); i += 7; break;
                        case "Z": t.ClosePath(); i++; break;
                        default: i++; break;
                    }
                }
                t.EoFill();
            }
            var img = Image.GetInstance(t);
            img.ScaleAbsolute(width, height);
            return img;
        }

        // Header logo for the schedule/invoice PDFs: vector for the standard Vaccine.pk logo, else the bitmap as-is.
        private static Image LoadHeaderLogo(PdfWriter writer, string path)
        {
            var img = Image.GetInstance(path);
            return IsVaccinePkLogo(img) ? VectorVaccinePkLogo(writer, 160f) : img;
        }

        // Loads the clinic logo with TRUE transparency but without a soft mask. An alpha PNG is embedded by
        // iTextSharp as RGB + /SMask, and many printer drivers rasterize that as a grey rectangle. Here the
        // alpha is converted to a 1-bit stencil (/Mask): printers treat it as a clip, and the paper colour
        // (white or yellow) shows through. Pure iTextSharp (no System.Drawing, unsupported on the Linux host).
        // Falls back to the original image if anything is unexpected.
        private static Image LoadOpaqueLogo(string path)
        {
            var img = Image.GetInstance(path);
            try
            {
                var smask = img.ImageMask;
                if (smask == null) return img;
                int w = (int)img.Width, h = (int)img.Height;
                if (img.Bpc != 8 || img.Colorspace != 3 || smask.Bpc != 8 || smask.Colorspace != 1) return img;
                byte[] rgb = RawImageBytes(img), alpha = RawImageBytes(smask);
                if (rgb.Length != w * h * 3 || alpha.Length != w * h) return img;
                int stride = (w + 7) / 8;
                var bits = new byte[stride * h];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        if (alpha[y * w + x] < 128) bits[y * stride + x / 8] |= (byte)(0x80 >> (x % 8)); // 1 = masked out
                var mask = Image.GetInstance(w, h, 1, 1, bits);
                mask.MakeMask();
                var res = Image.GetInstance(w, h, 3, 8, rgb);
                res.ImageMask = mask;
                return res;
            }
            catch
            {
                return img;
            }
        }

        private static byte[] RawImageBytes(Image i)
        {
            if (!i.Deflated) return i.RawData;
            using (var ms = new MemoryStream(i.RawData))
            using (var z = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionMode.Decompress))
            using (var o = new MemoryStream())
            {
                z.CopyTo(o);
                return o.ToArray();
            }
        }

        private class FooterPageEvent : PdfPageEventHelper
        {
            private readonly Context _db;
            private readonly int _childId;

            public FooterPageEvent(Context db, int childId)
            {
                _db = db;
                _childId = childId;
            }

            public override void OnEndPage(PdfWriter writer, Document document)
{
    PdfContentByte cb = writer.DirectContent;
    EnsurePlexFonts();
    int currentYear = Pkt.NowWall().Year;
    Font regularFont = PlexSans(8);
    Font footerFont = PlexSans(10);
    Font footerFont1 = PlexSans(10, bold: true);
    Font mrFont = PlexSans(9, bold: true);
    // Contact strip (address / phone / email) is bold per the template.
    Font contactFont = PlexSans(9, bold: true);

    // Fetch clinic details dynamically
    var clinicDetails = _db
        .Childs.Include(c => c.Clinic)
        .Where(c => c.Id == _childId)
        .Select(c => new
        {
            c.Clinic.Name,
            c.Clinic.RegNo,
            c.Clinic.Address,
            c.Clinic.PhoneNumber,
            c.Clinic.DoctorId,
        })
        .FirstOrDefault();

    if (clinicDetails != null)
    {
        var clinicName = clinicDetails.Name;
        var regNo = clinicDetails.RegNo;
        var address = clinicDetails.Address;
        var phoneNumber = clinicDetails.PhoneNumber;
        var email = "info@vaccine.pk";

        // Clinic line + MR No now live in the header — footer holds only the
        // verification note + contact strip (no duplicate clinic line / MR No here).

        // 3-column table for address, phone, email
        Font phoneFont = PlexSans(8, bold: true);

        PdfPTable contactTable = new PdfPTable(3);
        contactTable.TotalWidth = document.PageSize.Width - document.LeftMargin - document.RightMargin;
        contactTable.SetWidths(new float[] { 2, 1.6f, 2 });

        PdfPCell addressCell = new PdfPCell(new Phrase(address, contactFont))
        {
            Border = Rectangle.NO_BORDER,
            HorizontalAlignment = Element.ALIGN_LEFT,
            Padding = 5,
            BackgroundColor = new BaseColor(205, 205, 205)
        };
        PdfPCell phoneCell = new PdfPCell(new Phrase($"Phone: {phoneNumber}", phoneFont))
        {
            Border = Rectangle.NO_BORDER,
            HorizontalAlignment = Element.ALIGN_CENTER,
            Padding = 5,
            NoWrap = true,
            BackgroundColor = new BaseColor(205, 205, 205)
        };
        PdfPCell emailCell = new PdfPCell(new Phrase(email, contactFont))
        {
            Border = Rectangle.NO_BORDER,
            HorizontalAlignment = Element.ALIGN_RIGHT,
            Padding = 5,
            BackgroundColor = new BaseColor(205, 205, 205)
        };

        contactTable.AddCell(addressCell);
        contactTable.AddCell(phoneCell);
        contactTable.AddCell(emailCell);

        float contactTableTopY = document.BottomMargin + contactTable.TotalHeight;
        contactTable.WriteSelectedRows(0, -1, document.LeftMargin, contactTableTopY, cb);

        float footerTextY = contactTableTopY + 6f;

        // Horizontal separator line above the verification note (per the reference template).
        float dividerY = footerTextY + 16f;
        cb.SaveState();
        cb.SetLineWidth(0.7f);
        cb.SetColorStroke(BaseColor.LightGray);
        cb.MoveTo(document.LeftMargin, dividerY);
        cb.LineTo(document.PageSize.Width - document.RightMargin, dividerY);
        cb.Stroke();
        cb.RestoreState();

        // Dr. Salman (Doctor.Id == 1) has a dedicated site + verify page on vaccinepk.com.
        string verifyHost = clinicDetails.DoctorId == 1
            ? "https://vaccinepk.com/verify"
            : "https://vaccinationcentre.com/verify";
        Phrase verificationNote = new Phrase(
            "This is a computer generated verifiable certificate. It does not require physical stamp/signatures. " +
            $"For verification, scan the QR code or visit {verifyHost} and enter MR number.",
            regularFont
        );

        ColumnText noteColumn = new ColumnText(cb);
        noteColumn.SetSimpleColumn(
            verificationNote,
            document.LeftMargin + 5,
            document.BottomMargin + 8f,
            document.PageSize.Width - document.RightMargin,
            footerTextY + 12f,
            9f,
            Element.ALIGN_LEFT
        );
        noteColumn.Go();
    }
    else
    {
        ColumnText.ShowTextAligned(
            cb,
            Element.ALIGN_LEFT,
            new Phrase("Clinic details not found", footerFont),
            document.LeftMargin + 5,
            document.BottomMargin + 32f,
            0
        );

        Phrase fallbackNote = new Phrase(
            "This is a computer-generated verifiable certificate. It does not require physical stamp/signatures. " +
            "For verification, scan the QR code.",
            regularFont
        );

        ColumnText fallbackColumn = new ColumnText(cb);
        fallbackColumn.SetSimpleColumn(
            fallbackNote,
            document.LeftMargin + 5,
            document.BottomMargin + 10f,
            document.PageSize.Width - document.RightMargin,
            document.BottomMargin + 30f,
            9f,
            Element.ALIGN_LEFT
        );
        fallbackColumn.Go();
    }
}
        }

        [Owns(OwnerKind.Child, "id")]
        [HttpGet("Travel-PDF-Download/{id}")]
        public IActionResult GenerateVerifyTravelPdf(int id)
        {
            var fileUrl = $"https://myapi.vaccinationcentre.com/api/Child/Travel-PDF-Download-Verification/{id}";

            var child = _db.Childs
                .Include(c => c.Clinic)
                .Include(c => c.Schedules)
                    .ThenInclude(s => s.Dose)
                .Include(c => c.Schedules)
                    .ThenInclude(s => s.Brand)
                .FirstOrDefault(c => c.Id == id);

            string HtmlEncode(string value)
            {
                return System.Net.WebUtility.HtmlEncode(value ?? string.Empty);
            }

            string FormatDate(DateTime? value)
            {
                return value.HasValue ? value.Value.ToString("dd/MM/yyyy") : "-";
            }

            string FormatValidity(int? value)
            {
                if (!value.HasValue)
                {
                    return "-";
                }

                return GetYearOrMonthFromDays(value.Value);
            }

            var mrNo = MrNumber(id);
            var guardian = child?.FatherName ?? "-";
            var childName = child?.Name ?? "-";
            var city = child?.City ?? "-";
            var nationality = string.IsNullOrWhiteSpace(child?.Nationality) ? "-" : child?.Nationality;
            var passport = string.IsNullOrWhiteSpace(child?.CNIC) ? "-" : child?.CNIC;
            var dob = child?.DOB.ToString("dd/MM/yyyy") ?? "-";

            var completedSchedules = child?.Schedules
                .Where(s => s.IsDone || s.GivenDate.HasValue)
                .OrderBy(s => s.GivenDate ?? s.Date)
                .ToList() ?? new List<Schedule>();

            var statusText = completedSchedules.Count > 0 ? "Vaccinated" : "Not Vaccinated";
            var statusClass = completedSchedules.Count > 0 ? "status-ok" : "status-warn";

            var rows = new StringBuilder();
            if (completedSchedules.Count == 0)
            {
                rows.AppendLine("<tr><td colspan='7' class='empty'>No vaccination records found.</td></tr>");
            }
            else
            {
                foreach (var item in completedSchedules)
                {
                    rows.AppendLine($@"
                        <tr>
                            <td>{HtmlEncode(item.Dose?.Name ?? "-")}</td>
                            <td>{HtmlEncode(item.Brand?.Name ?? "-")}</td>
                            <td>{HtmlEncode(item.Manufacturer ?? "-")}</td>
                            <td>{HtmlEncode(item.Lot ?? "-")}</td>
                            <td>{HtmlEncode(FormatDate(item.GivenDate))}</td>
                            <td>{HtmlEncode(FormatDate(item.Expiry))}</td>
                            <td>{HtmlEncode(FormatValidity(item.Validity))}</td>
                        </tr>");
                }
            }

            string htmlContent = $@"
                                    <!DOCTYPE html>
                                    <html lang='en'>
                                    <head>
                                        <meta charset='UTF-8'>
                                        <meta name='viewport' content='width=device-width, initial-scale=1.0'>
                                        <title>Immunization Record</title>
                                        <style>
                                            :root {{
                                                --ink: #1f2933;
                                                --muted: #6b7280;
                                                --line: #e5e7eb;
                                                --brand: #0b4f6c;
                                                --brand-2: #0f7aa5;
                                                --accent: #2f9e44;
                                                --warn: #e67700;
                                                --card: #ffffff;
                                                --soft: #f3f6f9;
                                            }}
                                            * {{ box-sizing: border-box; }}
                                            body {{
                                                margin: 0;
                                                font-family: 'Trebuchet MS', Arial, sans-serif;
                                                color: var(--ink);
                                                background: radial-gradient(circle at top right, #e9f4fb 0%, #f7fbff 45%, #ffffff 100%);
                                            }}
                                            header {{
                                                background: linear-gradient(120deg, var(--brand) 0%, var(--brand-2) 100%);
                                                color: #fff;
                                                padding: 18px 16px;
                                                border-bottom: 4px solid #0a3d52;
                                            }}
                                            .brand {{
                                                display: flex;
                                                align-items: center;
                                                gap: 12px;
                                                font-size: 20px;
                                                font-weight: 700;
                                                letter-spacing: 0.5px;
                                            }}
                                            .brand-mark {{
                                                width: 38px;
                                                height: 38px;
                                                border-radius: 50%;
                                                background: #0a3d52;
                                                display: grid;
                                                place-items: center;
                                                font-weight: 800;
                                                font-size: 18px;
                                            }}
                                            .container {{
                                                max-width: 980px;
                                                margin: 0 auto;
                                                padding: 18px 16px 32px;
                                            }}
                                            .title {{
                                                font-size: 28px;
                                                font-weight: 800;
                                                margin: 18px 0 4px;
                                            }}
                                            .subtitle {{
                                                color: var(--muted);
                                                margin: 0 0 18px;
                                            }}
                                            .card {{
                                                background: var(--card);
                                                border: 1px solid var(--line);
                                                border-radius: 14px;
                                                box-shadow: 0 10px 22px rgba(15, 23, 42, 0.08);
                                                padding: 16px;
                                                margin-bottom: 18px;
                                            }}
                                            .status-bar {{
                                                display: grid;
                                                grid-template-columns: 1.2fr 1fr;
                                                gap: 12px;
                                            }}
                                            .status {{
                                                display: inline-flex;
                                                align-items: center;
                                                gap: 8px;
                                                padding: 8px 12px;
                                                border-radius: 999px;
                                                font-weight: 700;
                                                font-size: 14px;
                                            }}
                                            .status-ok {{ background: #e6fcf5; color: #0c6b58; border: 1px solid #96f2d7; }}
                                            .status-warn {{ background: #fff4e6; color: #a64900; border: 1px solid #ffd8a8; }}
                                            .info-grid {{
                                                display: grid;
                                                grid-template-columns: repeat(2, minmax(0, 1fr));
                                                gap: 8px 14px;
                                                margin-top: 10px;
                                            }}
                                            .info-item {{
                                                padding: 8px 10px;
                                                border-radius: 10px;
                                                background: var(--soft);
                                                border: 1px solid #e6edf3;
                                            }}
                                            .info-item span {{
                                                display: block;
                                                font-size: 12px;
                                                color: var(--muted);
                                            }}
                                            .info-item strong {{
                                                font-size: 14px;
                                                display: block;
                                                margin-top: 4px;
                                            }}
                                            .actions {{
                                                display: flex;
                                                gap: 12px;
                                                align-items: center;
                                                flex-wrap: wrap;
                                            }}
                                            .btn {{
                                                background: var(--brand);
                                                color: #fff;
                                                padding: 10px 16px;
                                                border-radius: 10px;
                                                text-decoration: none;
                                                font-weight: 700;
                                                box-shadow: 0 6px 12px rgba(11, 79, 108, 0.2);
                                            }}
                                            .table {{
                                                width: 100%;
                                                border-collapse: collapse;
                                                font-size: 13px;
                                            }}
                                            .table th,
                                            .table td {{
                                                padding: 10px 8px;
                                                border-bottom: 1px solid var(--line);
                                                text-align: left;
                                            }}
                                            .table th {{
                                                background: #f0f6fb;
                                                color: #0b4f6c;
                                                font-size: 12px;
                                                text-transform: uppercase;
                                                letter-spacing: 0.6px;
                                            }}
                                            .table .empty {{
                                                text-align: center;
                                                color: var(--muted);
                                                padding: 16px 8px;
                                            }}
                                            @media (max-width: 768px) {{
                                                .status-bar {{ grid-template-columns: 1fr; }}
                                                .info-grid {{ grid-template-columns: 1fr; }}
                                                .title {{ font-size: 22px; }}
                                            }}
                                        </style>
                                    </head>
                                    <body>
                                        <header>
                                            <div class='brand'>
                                                <div class='brand-mark'>V</div>
                                                Vaccine.pk Verification
                                            </div>
                                        </header>
                                        <div class='container'>
                                            <div class='title'>Immunization Record</div>
                                            <p class='subtitle'>Verified vaccination summary for travel and official use.</p>

                                            <div class='card status-bar'>
                                                <div>
                                                    <div class='status {statusClass}'>Status: {HtmlEncode(statusText)}</div>
                                                    <div class='info-grid'>
                                                        <div class='info-item'>
                                                            <span>MR No.</span>
                                                            <strong>{HtmlEncode(mrNo)}</strong>
                                                        </div>
                                                        <div class='info-item'>
                                                            <span>Name</span>
                                                            <strong>{HtmlEncode(childName)}</strong>
                                                        </div>
                                                        <div class='info-item'>
                                                            <span>S/D/W/O</span>
                                                            <strong>{HtmlEncode(guardian ?? "-")}</strong>
                                                        </div>
                                                        <div class='info-item'>
                                                            <span>Passport / CNIC</span>
                                                            <strong>{HtmlEncode(passport)}</strong>
                                                        </div>
                                                        <div class='info-item'>
                                                            <span>Date of Birth</span>
                                                            <strong>{HtmlEncode(dob)}</strong>
                                                        </div>
                                                        <div class='info-item'>
                                                            <span>City / Nationality</span>
                                                            <strong>{HtmlEncode(city)} / {HtmlEncode(nationality)}</strong>
                                                        </div>
                                                    </div>
                                                </div>
                                                <div class='actions'>
                                                    <a class='btn' href='{fileUrl}' target='_blank'>Open PDF</a>
                                                    <div class='subtitle'>Use the PDF for printing or offline sharing.</div>
                                                </div>
                                            </div>

                                            <div class='card'>
                                                <h3>Vaccines</h3>
                                                <table class='table'>
                                                    <thead>
                                                        <tr>
                                                            <th>Vaccine</th>
                                                            <th>Brand</th>
                                                            <th>Manufacturer</th>
                                                            <th>Batch/Lot</th>
                                                            <th>Date Given</th>
                                                            <th>Expiry</th>
                                                            <th>Validity</th>
                                                        </tr>
                                                    </thead>
                                                    <tbody>
                                                        {rows}
                                                    </tbody>
                                                </table>
                                            </div>
                                        </div>
                                    </body>
                                    </html>";

            return new ContentResult
            {
                Content = htmlContent,
                ContentType = "text/html",
                StatusCode = 200
            };
        }

        // Superseded by AgentController.GetAllAgents (GET api/Agent) — the registration form's
        // Agent dropdown now lists real Agent records (Id/Name/Phone) instead of distinct
        // free-text Child.Agent strings, since agents are global rather than per-doctor and
        // Child.AgentId is now a real foreign key (see ChildDTO.AgentId / Child.AgentId).

        // ── IMMUNIZATION CARD: FRONT SIDE (Page 1) ────────────────────────
        [Owns(OwnerKind.Child, "id")]
        [HttpGet("{id}/immunization-card-front")]
        public IActionResult ImmunizationCardFront(int id)
        {
            var child = _db.Childs
                .Include(c => c.User)
                .Include(c => c.Clinic).ThenInclude(cl => cl.Doctor)
                .FirstOrDefault(c => c.Id == id);
            if (child == null) return NotFound("Child not found");

            var doctor = child.Clinic?.Doctor;
            var clinic = child.Clinic;

            EnsurePlexFonts();

            using var ms = new MemoryStream();
            var doc = new Document(PageSize.A5, 18, 18, 18, 18);
            var writer = PdfWriter.GetInstance(doc, ms);
            writer.CloseStream = false;
            doc.Open();

            // ── Fonts (IBM Plex Sans, embedded) ──────────────────────────────
            var normXs  = PlexSans(8f);
            var normSm  = PlexSans(10f);
            var boldSm  = PlexSans(10f, true);
            var normMd  = PlexSans(10f);
            var boldMd  = PlexSans(13f, true);
            var boldLg  = PlexSans(13f, true);
            var titleFt = PlexSans(14f, true);
            var hdrWhite= new Font(_plexSansBold, 11f, Font.NORMAL, BaseColor.White);
            var hdrBg   = new BaseColor(21, 101, 192);
            var altBg   = new BaseColor(249, 250, 253);

            // ── TOP SECTION ──────────────────────────────────────────────────
            var topTable = new PdfPTable(2) { WidthPercentage = 100 };
            topTable.SetWidths(new float[] { 50f, 50f });

            // ── LEFT: IMMUNIZATION CARD title + patient info table ───────────
            var leftContent = new PdfPTable(2);
            leftContent.SetWidths(new float[] { 32f, 68f });
            leftContent.WidthPercentage = 100;
            // value column ≈ 68% of half-page minus cell padding on both sides
            float valColPt = ((doc.PageSize.Width - 36f) * 0.5f - 8f) * 0.68f - 10f;
            var infoValBf  = _plexSans;
            Font FitFont(string text) {
                float maxSize = 10f;
                if (string.IsNullOrEmpty(text)) return normSm;
                float w = infoValBf.GetWidthPoint(text, maxSize);
                if (w <= valColPt) return normSm;
                return PlexSans(Math.Max(maxSize * valColPt / w, 6f));
            }
            void InfoRow(string label, string val) {
                leftContent.AddCell(new PdfPCell(new Phrase(label, boldSm)) { Border = Rectangle.BOX, Padding = 5 });
                leftContent.AddCell(new PdfPCell(new Phrase(val ?? "", FitFont(val ?? ""))) { Border = Rectangle.BOX, Padding = 5 });
            }
            InfoRow("Name",     child.Name);
            InfoRow("MR No",    MrNumber(child.Id));
            InfoRow("S/D/W of", child.FatherName ?? "");
            InfoRow("DoB",      child.DOB.ToString("dd-MM-yyyy"));
            InfoRow("City",     child.City ?? "");
            var mobileRaw = child.User?.MobileNumber ?? "";
            var mobileDisplay = string.IsNullOrWhiteSpace(mobileRaw) ? "" : "+92 " + mobileRaw;
            InfoRow("Phone",    mobileDisplay);

            var leftCell = new PdfPCell { Border = 0, Padding = 4 };
            leftCell.AddElement(new Paragraph("IMMUNIZATION CARD", titleFt)
                { Alignment = Element.ALIGN_CENTER, SpacingAfter = 5f });
            leftCell.AddElement(leftContent);
            topTable.AddCell(leftCell);

            // ── RIGHT: Logo (GREEN) + Doctor box (RED) ───────────────────────
            var rightCell = new PdfPCell { Border = 0, Padding = 4 };

            // GREEN area: clinic logo + clinic name (matching schedule top-right)
            var logoPath = clinic?.MonogramImage != null
                ? Path.Combine(_host.ContentRootPath, clinic.MonogramImage) : null;

            if (logoPath != null && System.IO.File.Exists(logoPath))
            {
                try
                {
                    var logo = iTextSharpImage.GetInstance(logoPath);
                    logo.ScaleAbsolute(120f, 60f);
                    logo.Alignment = Element.ALIGN_CENTER;
                    rightCell.AddElement(logo);
                }
                catch { /* skip logo if load fails */ }
            }

            // Doctor name (no box)
            rightCell.AddElement(new Paragraph(doctor?.DisplayName ?? doctor?.FirstName ?? "", boldMd)
                { Alignment = Element.ALIGN_CENTER, SpacingBefore = 4f });

            // Additional info from doctor profile
            var additionalInfo = doctor?.AdditionalInfo ?? "";
            if (!string.IsNullOrWhiteSpace(additionalInfo))
                rightCell.AddElement(new Paragraph(additionalInfo, normXs)
                    { Alignment = Element.ALIGN_CENTER, SpacingBefore = 2f });

            topTable.AddCell(rightCell);
            topTable.SpacingAfter = 5f;
            doc.Add(topTable);

            // ── SCHEDULE TABLE ────────────────────────────────────────────────
            doc.Add(new Paragraph("LATEST IMMUNIZATION SCHEDULE", boldLg)
                { Alignment = Element.ALIGN_CENTER });
            doc.Add(new Paragraph("FOR KIDS LIVING IN PAKISTAN", normMd)
                { Alignment = Element.ALIGN_CENTER, SpacingAfter = 4f });

            var schedTable = new PdfPTable(2) { WidthPercentage = 100 };
            schedTable.SetWidths(new float[] { 28f, 72f });

            PdfPCell SHdr(string t) => new PdfPCell(new Phrase(t, hdrWhite))
                { BackgroundColor = hdrBg, Padding = 5, HorizontalAlignment = Element.ALIGN_CENTER };
            void SRow(string age, string vax, bool shade = false) {
                var bg = shade ? altBg : BaseColor.White;
                schedTable.AddCell(new PdfPCell(new Phrase(age, normSm)) { Padding = 5, BackgroundColor = bg });
                schedTable.AddCell(new PdfPCell(new Phrase(vax, normSm)) { Padding = 5, BackgroundColor = bg });
            }
            schedTable.AddCell(SHdr("Age")); schedTable.AddCell(SHdr("Vaccines"));
            SRow("Birth",         "BCG, OPV, Hepatitis B");
            SRow("6-8 Weeks",     "OPV/IPV, DPT, HBV, Hib, PCV, Rotavirus GE",  true);
            SRow("10-16 Weeks",   "OPV/IPV, DPT, HBV, Hib, PCV, Rotavirus GE");
            SRow("14-24 Weeks",   "OPV/IPV, DPT, HBV, Hib, PCV",               true);
            SRow("6 & 7 Months",  "Influenza");
            SRow("9 Months",      "MR, TCV, IPV, MenACWY",                      true);
            SRow("12-15 Months",  "Chickenpox, Hepatitis A, MenACWY, MMR, PCV, Cholera");
            SRow("18-21 Months",  "Hepatitis A, IPV, DPT, HBV, Hib",            true);
            SRow("3-4 Years",     "MMR, Chickenpox, Typhoid");
            SRow("5 Years",       "PPSV, Covid19",                               true);
            SRow("7 Years",       "Tdap");
            SRow("9 Years",       "HPV",                                         true);
            schedTable.SpacingAfter = 0f;
            doc.Add(schedTable);

            // ── FOOTER + DISCLAIMER pinned to absolute bottom of page ─────────
            var footerLine = new StringBuilder();
            footerLine.Append(clinic?.Name ?? "");
            if (!string.IsNullOrEmpty(clinic?.Address))  footerLine.Append("  |  " + clinic.Address);
            if (!string.IsNullOrEmpty(clinic?.PhoneNumber)) footerLine.Append("  |  " + clinic.PhoneNumber);

            var cb = writer.DirectContent;
            float pageW  = doc.PageSize.Width;
            float lm = 18f, bm = 18f;
            float contentW = pageW - lm - lm;

            // Footer bar (blue) at very bottom
            float footerH = 22f;
            cb.SaveState();
            cb.SetColorFill(new BaseColor(21, 101, 192));
            cb.Rectangle(lm, bm, contentW, footerH);
            cb.Fill();
            cb.RestoreState();
            ColumnText.ShowTextAligned(cb, Element.ALIGN_CENTER,
                new Phrase(footerLine.ToString(),
                    new Font(_plexSansBold, 8f, Font.NORMAL, BaseColor.White)),
                pageW / 2f, bm + 7f, 0f);

            // Disclaimer text just above footer (half-line gap above the bar)
            float disclaimerBottom = bm + footerH + 5f;
            float disclaimerTop    = disclaimerBottom + 36f;
            var disclaimerCt = new ColumnText(cb);
            disclaimerCt.SetSimpleColumn(lm, disclaimerBottom, pageW - lm, disclaimerTop);
            disclaimerCt.Leading = 9f;   // tight single-spacing (ColumnText.Leading governs, not Phrase leading)
            disclaimerCt.AddText(new Phrase(
                "Vaccines can cause fever, redness, rashes and pain. Rotarix vaccine can have loose " +
                "motions and intestinal complications. Pertussis vaccine may cause excessive crying " +
                "episodes and fits also rarely. This immunization card is valid to produce on demand at " +
                "all embassies, airports and schools of the world.",
                normXs));
            disclaimerCt.Go();

            doc.Close();
            var pdfBytes = ms.ToArray();
            var fileName = $"{FileNamePart(child.Name)}_ImmunizationCard_{Pkt.NowWall():yyyyMMdd}.pdf";
            return File(pdfBytes, "application/pdf", fileName);
        }

        // ── IMMUNIZATION CARD: VACCINE WISE (Page 2) ──────────────────────
        [Owns(OwnerKind.Child, "id")]
        [HttpGet("{id}/immunization-card-vaccine")]
        public IActionResult ImmunizationCardVaccineWise(int id)
        {
            var dbChild = _db.Childs
                .Include(c => c.User)
                .Include(c => c.Clinic).ThenInclude(cl => cl.Doctor)
                .FirstOrDefault(c => c.Id == id);
            if (dbChild == null) return NotFound("Child not found");

            EnsurePlexFonts();

            using var ms = new MemoryStream();
            var doc = new Document(PageSize.A5, 15, 15, 15, 15);
            PdfWriter.GetInstance(doc, ms).CloseStream = false;
            doc.Open();

            var boldSm = PlexSans(8f, true);
            var normSm = PlexSans(7.5f);
            var boldMd = PlexSans(11f, true);
            var normTy = PlexSans(7f);
            var normNm = PlexSans(8f);
            var hBg    = new BaseColor(21, 101, 192);
            var altBg  = new BaseColor(249, 250, 253);

            // ── Header: two centred lines ────────────────────────────────────
            doc.Add(new Paragraph($"IMMUNIZATION RECORD (MR No: {MrNumber(dbChild.Id)})", boldMd)
                { Alignment = Element.ALIGN_CENTER, SpacingAfter = 2f });

            var nameLine = new Paragraph { Alignment = Element.ALIGN_CENTER, SpacingAfter = 8f };
            nameLine.Add(new Chunk(dbChild.Name, boldSm));
            nameLine.Add(new Chunk("   S/D/W of   " + (dbChild.FatherName ?? ""), normNm));
            doc.Add(nameLine);

            // ── Hardcoded vaccine-wise template with rowspan ─────────────────
            // (vaccineName, doseNumber 0=blank, ageLabel)
            var template = new List<(string Vaccine, int DoseNum, string Age)>
            {
                ("BCG, OPV",                    0, "At Birth"),
                ("Hepatitis B",                 0, "At Birth"),
                ("IPV,DPT,HBV,Hib",             1, "6-8 Weeks"),
                ("IPV,DPT,HBV,Hib",             2, "10-16 Weeks"),
                ("IPV,DPT,HBV,Hib",             3, "14-24 Weeks"),
                ("IPV,DPT,HBV,Hib",             4, "21-24 Months"),
                ("Pneumococcal",                1, "6-8 Weeks"),
                ("Pneumococcal",                2, "10-16 Weeks"),
                ("Pneumococcal",                3, "14-24 Weeks"),
                ("Pneumococcal",                4, "12-15 Months"),
                ("Rotavirus GE",                1, "6-8 Weeks"),
                ("Rotavirus GE",                2, "10-16 Weeks"),
                ("Influenza (Yearly)",          1, "6, 7 Months"),
                ("Meningococcal\n(Men ACWY)",   1, "9 Months"),
                ("Meningococcal\n(Men ACWY)",   2, "12 Months"),
                ("Typhoid/TCV",                 1, "9 Months"),
                ("MR (Measles, Rubella)",       1, "9 Months"),
                ("MMR (Measles,\nMumps, Rubella)", 1, "15 Months"),
                ("MMR (Measles,\nMumps, Rubella)", 2, "30 Months"),
                ("Chickenpox",                  1, "12-15 Months"),
                ("Chickenpox",                  2, "2 Years"),
                ("Hepatitis A",                 1, "12-15 Months"),
                ("Hepatitis A",                 2, "18-21 Months"),
                ("PPSV/PCV",                    1, "4-6 Years"),
                ("DTaP",                        2, "4-6 Years"),
            };

            // Count how many rows each vaccine name spans
            var spanCount = new Dictionary<string, int>();
            foreach (var row in template)
                spanCount[row.Vaccine] = spanCount.ContainsKey(row.Vaccine)
                    ? spanCount[row.Vaccine] + 1 : 1;

            var tbl = new PdfPTable(8) { WidthPercentage = 100 };
            tbl.SetWidths(new float[] { 22f, 5f, 14f, 14f, 10f, 10f, 14f, 10f });

            PdfPCell Hdr(string t) => new PdfPCell(
                new Phrase(t, new Font(_plexSansBold, 7f, Font.NORMAL, BaseColor.White)))
                { BackgroundColor = hBg, Padding = 4, HorizontalAlignment = Element.ALIGN_CENTER };
            tbl.AddCell(Hdr("VACCINES")); tbl.AddCell(Hdr("#")); tbl.AddCell(Hdr("AGE"));
            tbl.AddCell(Hdr("GIVEN")); tbl.AddCell(Hdr("Wt(kg)")); tbl.AddCell(Hdr("OFC"));
            tbl.AddCell(Hdr("BRAND")); tbl.AddCell(Hdr("Sign."));

            var emittedVaccine = new HashSet<string>();
            int rowIdx2 = 0;
            foreach (var row in template)
            {
                var bg = rowIdx2 % 2 == 0 ? BaseColor.White : altBg;
                PdfPCell C(string v, int rs = 1) => new PdfPCell(new Phrase(v, normSm))
                    { Padding = 3.5f, BackgroundColor = bg, Rowspan = rs };   // 4 pushed the last empty row onto a second page

                if (!emittedVaccine.Contains(row.Vaccine))
                {
                    var span = spanCount[row.Vaccine];
                    var nameCell = new PdfPCell(new Phrase(row.Vaccine, boldSm))
                        { Padding = 3.5f, BackgroundColor = bg, Rowspan = span,
                          VerticalAlignment = Element.ALIGN_MIDDLE };
                    tbl.AddCell(nameCell);
                    emittedVaccine.Add(row.Vaccine);
                }

                string numStr = row.DoseNum > 0 ? row.DoseNum.ToString() : "";
                tbl.AddCell(C(numStr)); tbl.AddCell(C(row.Age));
                tbl.AddCell(C("")); tbl.AddCell(C("")); tbl.AddCell(C(""));
                tbl.AddCell(C("")); tbl.AddCell(C(""));
                rowIdx2++;
            }
            tbl.SpacingAfter = 8f;
            doc.Add(tbl);

            AddRecurringVaccinesFooter(doc, normTy, boldSm);
            doc.Close();

            var pdfBytes = ms.ToArray();
            return File(pdfBytes, "application/pdf",
                $"{FileNamePart(dbChild.Name)}_VaccineWise_{Pkt.NowWall():yyyyMMdd}.pdf");
        }

        // ── IMMUNIZATION CARD: AGE WISE (Page 3) ──────────────────────────
        [Owns(OwnerKind.Child, "id")]
        [HttpGet("{id}/immunization-card-age")]
        public IActionResult ImmunizationCardAgeWise(int id)
        {
            var dbChild = _db.Childs
                .Include(c => c.User)
                .Include(c => c.Clinic).ThenInclude(cl => cl.Doctor)
                .FirstOrDefault(c => c.Id == id);
            if (dbChild == null) return NotFound("Child not found");

            EnsurePlexFonts();

            using var ms = new MemoryStream();
            var doc = new Document(PageSize.A5, 15, 15, 15, 15);
            PdfWriter.GetInstance(doc, ms).CloseStream = false;
            doc.Open();

            var boldSm = PlexSans(8f, true);
            var normSm = PlexSans(7.5f);
            var boldMd = PlexSans(11f, true);
            var normTy = PlexSans(7f);
            var hBg    = new BaseColor(21, 101, 192);
            var altBg  = new BaseColor(249, 250, 253);

            // ── Header: two centred lines ────────────────────────────────────
            doc.Add(new Paragraph($"IMMUNIZATION RECORD (MR No: {MrNumber(dbChild.Id)})", boldMd)
                { Alignment = Element.ALIGN_CENTER, SpacingAfter = 2f });

            var nameLine = new Paragraph { Alignment = Element.ALIGN_CENTER, SpacingAfter = 8f };
            nameLine.Add(new Chunk(dbChild.Name, boldSm));
            nameLine.Add(new Chunk("   S/D/W of   " + (dbChild.FatherName ?? ""), normSm));
            doc.Add(nameLine);

            // ── Hardcoded age-wise template with rowspan ─────────────────────
            // (ageLabel, vaccineText)
            var template = new List<(string Age, string Vaccine)>
            {
                ("At Birth",    "BCG, OPV"),
                ("At Birth",    "Hepatitis B"),
                ("6 Weeks",     "IPV,DPT,HBV,Hib 1"),
                ("6 Weeks",     "Rotavirus GE 1"),
                ("10 Weeks",    "Pneumococcal 1"),
                ("10 Weeks",    "Rotavirus GE 2"),
                ("14 Weeks",    "IPV,DPT,HBV,Hib 2"),
                ("14 Weeks",    "Pneumococcal 2"),
                ("18 Weeks",    "IPV,DPT,HBV,Hib 3"),
                ("18 Weeks",    "Pneumococcal 3"),
                ("6, 7 Months", "Flu (Yearly)"),
                ("9 Months",    "MenACWY 1"),
                ("9 Months",    "Typhoid/TCV"),
                ("9 Months",    "MR 1"),
                ("1 Year",      "Chickenpox 1"),
                ("1 Year",      "MenACWY 2"),
                ("13 Months",   "Pneumococcal 4"),
                ("13 Months",   "Hepatitis A 1"),
                ("15 Months",   "MMR 1"),
                ("18 Months",   "IPV,DPT,HBV,Hib 4"),
                ("19 Months",   "Hepatitis A 2"),
                ("2 Years",     "Chickenpox 2"),
                ("30 Months",   "MMR 2"),
                ("4-6 Years",   "PPSV/PCV"),
                ("4-6 Years",   "DtaP"),
            };

            // Count rowspan per age label (preserving order — track by first occurrence)
            var ageOrder = new List<string>();
            var ageSpan  = new Dictionary<string, int>();
            foreach (var row in template)
            {
                if (!ageSpan.ContainsKey(row.Age)) { ageSpan[row.Age] = 0; ageOrder.Add(row.Age); }
                ageSpan[row.Age]++;
            }

            var tbl = new PdfPTable(7) { WidthPercentage = 100 };
            tbl.SetWidths(new float[] { 16f, 28f, 14f, 10f, 10f, 12f, 10f });

            PdfPCell Hdr(string t) => new PdfPCell(
                new Phrase(t, new Font(_plexSansBold, 7f, Font.NORMAL, BaseColor.White)))
                { BackgroundColor = hBg, Padding = 4, HorizontalAlignment = Element.ALIGN_CENTER };
            tbl.AddCell(Hdr("AGE")); tbl.AddCell(Hdr("VACCINES")); tbl.AddCell(Hdr("GIVEN"));
            tbl.AddCell(Hdr("Wt(kg)")); tbl.AddCell(Hdr("OFC")); tbl.AddCell(Hdr("BRAND")); tbl.AddCell(Hdr("Sign."));

            var emittedAge = new HashSet<string>();
            int rowIdx3 = 0;
            foreach (var row in template)
            {
                var bg = rowIdx3 % 2 == 0 ? BaseColor.White : altBg;
                PdfPCell C(string v) => new PdfPCell(new Phrase(v, normSm))
                    { Padding = 4, BackgroundColor = bg };

                if (!emittedAge.Contains(row.Age))
                {
                    var ageCell = new PdfPCell(new Phrase(row.Age, boldSm))
                        { Padding = 4, BackgroundColor = bg, Rowspan = ageSpan[row.Age],
                          VerticalAlignment = Element.ALIGN_MIDDLE };
                    tbl.AddCell(ageCell);
                    emittedAge.Add(row.Age);
                }

                tbl.AddCell(C(row.Vaccine));
                tbl.AddCell(C("")); tbl.AddCell(C("")); tbl.AddCell(C(""));
                tbl.AddCell(C("")); tbl.AddCell(C(""));
                rowIdx3++;
            }
            tbl.SpacingAfter = 8f;
            doc.Add(tbl);

            AddRecurringVaccinesFooter(doc, normTy, boldSm);
            doc.Close();

            var pdfBytes = ms.ToArray();
            return File(pdfBytes, "application/pdf",
                $"{FileNamePart(dbChild.Name)}_AgeWise_{Pkt.NowWall():yyyyMMdd}.pdf");
        }

        private void AddRecurringVaccinesFooter(Document doc, iTextSharpFont normFont, iTextSharpFont boldFont)
        {
            var footTbl = new PdfPTable(6) { WidthPercentage = 100 };
            var hBg = new BaseColor(21, 101, 192);
            PdfPCell FHdr(string t) => new PdfPCell(new Phrase(t, new Font(_plexSansBold, 6f, Font.NORMAL, BaseColor.White)))
                { BackgroundColor = hBg, Padding = 2, HorizontalAlignment = Element.ALIGN_CENTER };
            PdfPCell FCell(string t = "") => new PdfPCell(new Phrase(t, normFont))
                { Padding = 2, MinimumHeight = 14f, HorizontalAlignment = Element.ALIGN_CENTER };

            footTbl.AddCell(FHdr("Flu")); footTbl.AddCell(FHdr("Typhoid"));
            footTbl.AddCell(FHdr("Covid-19")); footTbl.AddCell(FHdr("HPV"));
            footTbl.AddCell(FHdr("Tdap")); footTbl.AddCell(FHdr("MMR 3"));

            footTbl.AddCell(FCell("Yearly")); footTbl.AddCell(FCell("Every 3rd Year"));
            footTbl.AddCell(FCell("5 Years")); footTbl.AddCell(FCell("9 Years"));
            footTbl.AddCell(FCell("12 Years")); footTbl.AddCell(FCell("Teenage"));

            // 3 blank rows for filling in
            for (int i = 0; i < 3; i++)
            {
                footTbl.AddCell(FCell()); footTbl.AddCell(FCell());
                footTbl.AddCell(FCell()); footTbl.AddCell(FCell());
                footTbl.AddCell(FCell()); footTbl.AddCell(FCell());
            }
            doc.Add(footTbl);
        }

        // GET: api/Child/agent-search?query=8972  OR  query=2025-123  OR  query=1234567890123
        [RolesOnly("AGENT", "SUPERADMIN", "DOCTOR", "PA", "MANAGER")]
        [HttpGet("agent-search")]
        public ActionResult<object> AgentSearch([FromQuery] string query)
        {
            if (string.IsNullOrWhiteSpace(query))
                return BadRequest(new { IsSuccess = false, Message = "Search query is required." });

            query = query.Trim();
            Child child = null;

            // Try MR number: the plain ID, or YYYY-ID on documents printed before 2026-12-29
            var parts = query.Split('-');
            if (parts.Length <= 2 && int.TryParse(parts[^1], out int childId))
            {
                child = _db.Childs
                    .Where(c => c.Type == "Travel" && c.Id == childId)
                    .FirstOrDefault();
            }

            // Fallback: search by CNIC / passport
            if (child == null)
            {
                child = _db.Childs
                    .Where(c => c.Type == "Travel" && c.CNIC == query)
                    .FirstOrDefault();
            }

            if (child == null)
                return NotFound(new { IsSuccess = false, Message = "No travel patient found with the given MR number or CNIC/Passport." });

            return Ok(new
            {
                IsSuccess = true,
                ResponseData = new
                {
                    child.Id,
                    child.Name,
                    child.FatherName,
                    child.CNIC,
                    MrNo = MrNumber(child.Id),
                    VerificationUrl = $"https://myapi.vaccinationcentre.com/api/Child/Travel-PDF-Download/{child.Id}"
                }
            });
        }

        // GET: api/Child/{id}/agent-travel-pdf  — same travel PDF with diagonal VERIFICATION COPY watermark
        [RolesOnly("AGENT", "SUPERADMIN", "DOCTOR", "PA", "MANAGER")]
        [HttpGet("{id}/agent-travel-pdf")]
        public IActionResult AgentTravelPdf(int id)
        {
            var child = _db.Childs.Where(c => c.Id == id).FirstOrDefault();
            if (child == null)
                return NotFound("Patient not found.");

            var sourceStream = CreateTravelPdf(id);
            if (sourceStream == null)
                return NotFound("Could not generate certificate.");

            var sourceBytes = sourceStream.ToArray();

            using (var reader = new PdfReader(sourceBytes))
            using (var outputMs = new MemoryStream())
            {
                var stamper = new PdfStamper(reader, outputMs);
                var bf = BaseFont.CreateFont(BaseFont.HELVETICA_BOLD, BaseFont.WINANSI, BaseFont.NOT_EMBEDDED);

                for (int p = 1; p <= reader.NumberOfPages; p++)
                {
                    var pageSize = reader.GetPageSizeWithRotation(p);
                    float cx = pageSize.Width / 2f;
                    float cy = pageSize.Height / 2f;

                    // Font size to span ~2/3 of page diagonally
                    float fontSize = pageSize.Width * 0.09f;

                    var over = stamper.GetOverContent(p);
                    over.SaveState();

                    var gs = new PdfGState();
                    gs.FillOpacity = 0.18f;
                    gs.StrokeOpacity = 0.18f;
                    over.SetGState(gs);

                    over.BeginText();
                    over.SetFontAndSize(bf, fontSize);
                    over.SetColorFill(new BaseColor(180, 0, 0));
                    over.ShowTextAligned(Element.ALIGN_CENTER, "VERIFICATION COPY", cx, cy, 45);
                    over.EndText();

                    over.RestoreState();
                }

                stamper.Close();

                var fileName = FileNamePart(child.Name) + "_Verification_Copy_" +
                               Pkt.NowWall().ToString("MMMM-dd-yyyy") + ".pdf";
                return File(outputMs.ToArray(), "application/pdf", fileName);
            }
        }

        // GET: api/Child/{id}/agent-record?agentId=... — read-only vaccination record for a
        // patient the given agent referred. Authorization boundary is the AgentId match itself
        // (no separate auth layer exists app-wide — see No API Auth Middleware): a mismatched
        // or missing agentId returns NotFound, same response as a truly unknown child, so this
        // never confirms/denies a child's existence to a caller who isn't its referring agent.
        // Intentionally NOT the full ScheduleDTO/vaccine.page shape — agents get given/due
        // status only, no payment mode, invoice IDs, brand/lot, or staff identity fields, same
        // boundary as what a travel certificate already shows publicly.
        [Owns(OwnerKind.Agent, "agentId")]
        [HttpGet("{id}/agent-record")]
        public async Task<ActionResult<object>> GetAgentChildRecord(int id, [FromQuery] long agentId)
        {
            if (agentId <= 0)
                return BadRequest(new { IsSuccess = false, Message = "agentId is required." });

            var child = await _db.Childs
                .Include(c => c.User)
                .Include(c => c.Schedules)
                    .ThenInclude(s => s.Dose)
                .FirstOrDefaultAsync(c => c.Id == id);

            if (child == null || child.AgentId != agentId)
                return NotFound(new { IsSuccess = false, Message = "Patient not found." });

            var today = Pkt.NowWall().Date;
            var doses = child.Schedules
                .OrderBy(s => s.Date)
                .Select(s => new
                {
                    s.Id,
                    VaccineName = s.Dose != null ? s.Dose.Name : "",
                    DueDate = s.Date.ToString("yyyy-MM-dd"),
                    GivenDate = s.GivenDate.HasValue ? s.GivenDate.Value.ToString("yyyy-MM-dd") : null,
                    Status = s.IsDone ? "Given" : (s.Date.Date < today ? "Overdue" : "Due")
                })
                .ToList();

            return Ok(new
            {
                IsSuccess = true,
                ResponseData = new
                {
                    child.Id,
                    child.Name,
                    Guardian = child.FatherName,
                    child.Gender,
                    DOB = child.DOB.ToString("yyyy-MM-dd"),
                    MobileNumber = child.User != null ? child.User.MobileNumber : null,
                    Doses = doses
                }
            });
        }
    }
}