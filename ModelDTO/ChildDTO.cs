using System.Collections.Generic;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using System;

namespace VaccineAPI.ModelDTO
{

    public class SiblingDTO
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
    }

    public class ChildDTO
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public string MobileNumber { get; set; } = "";
        public string Password { get; set; } = "";
        public string StreetAddress { get; set; } = "";
        public string Guardian { get; set; } = "";
        public string FatherName { get; set; } = "";
        public string Email { get; set; } = "";

        [JsonConverter(typeof(OnlyDateConverter))]
        public DateTime DOB { get; set; }

        public string CountryCode { get; set; } = "";
        public string Gender { get; set; } = "";
        public bool IsSkip { get; set; }
        // Number change: null = doctor not asked yet; list (maybe empty) = siblings ticked to move with this patient.
        public List<long> MoveSiblingIds { get; set; }
        // Filled only on the SiblingsOnNumber warning.
        public List<SiblingDTO> Siblings { get; set; }
        public string City { get; set; } = "Rawalpindi";
        // Legacy free-text referral field, no longer written by the registration form.
        public string Agent { get; set; } = "";
        // Referring agent for any patient type. Null means "Vaccine.pk" — no referral fee.
        public long? AgentId { get; set; }
        public string Nationality { get; set; } = "";
        public string CNIC { get; set; } = "";
        public bool IsEPIDone { get; set; }
        // EPI Plus sub-choice: false (default) = "Mark as Given" - existing behaviour, EPI-history
        // doses inserted as already administered. true = "Schedule Only" - the same EPI dose set
        // and dates, inserted as not-yet-given (Due/Missed like any other upcoming dose). Only
        // meaningful when IsEPIDone is true; ignored otherwise.
        public bool IsEpiScheduleOnly { get; set; }
        public bool IsVerified { get; set; }
        public bool IsInactive { get; set; }
        public long ClinicId { get; set; }
        public string ClinicName { get; set; } = "";
        public bool IsPAApprove { get; set; }
        public long? AddedByPaId { get; set; }
        public string AddedByPaName { get; set; } = "";
        public long? AddedByAgentId { get; set; }
        [JsonIgnore]
        public ClinicDTO Clinic { get; set; } = null!;
        // Filled by the schedule endpoint only, for the parent app's "WhatsApp the clinic" buttons, and only for
        // Doctor 1's patients: other doctors' parents get no contact button (owner's decision).
        public string? ClinicPhone { get; set; }
        // One-tap record link for the registration WhatsApp. Filled only by POST child, for signed-in staff.
        public string? RecordUrl { get; set; }

        public long UserId { get; set; }
        public UserDTO User { get; set; } = null!;
        public bool IsBrand { get; set; }
        public string Type { get; set; } = "";
        public bool IsConsultationFee { get; set; }
        public bool IsHomeBookingDoctor { get; set; }

        //To select Vaccine of the child on add-new-child page
        public List<VaccineDTO> ChildVaccines { get; set; } = new List<VaccineDTO>();

        public List<ScheduleDTO> Schedules { get; set; } = new List<ScheduleDTO>();

        [JsonConverter(typeof(OnlyDateConverter))]
        public DateTime InvoiceDate { get; set; }

        public DateTime? LastBirthdayAlertSentAt { get; set; }
        public DateTime? BirthdayEmailSentAt { get; set; }
        public DateTime? BirthdaySmsSentAt { get; set; }
        public DateTime? BirthdayCallAt { get; set; }

    }

}