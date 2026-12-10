using System.Collections.Generic;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using System;

namespace VaccineAPI.Models
{

    public class Child
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Usage", "CA2214:DoNotCallOverridableMethodsInConstructors")]
        public Child()
        {
            this.FollowUps = new HashSet<FollowUp>();
            this.Schedules = new HashSet<Schedule>();
        }
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public string Guardian { get; set; } = "";
        public string FatherName { get; set; } = "";
        public string Email { get; set; } = "";
        public System.DateTime DOB { get; set; }
        public string Gender { get; set; } = "";
        public string City { get; set; } = "";
        // Legacy free-text referral field — no longer written by the registration form
        // (see AgentId below), kept only so historical Travel patients' names still render.
        public string Agent { get; set; } = "";
        // Referring agent, selectable at registration for any patient type. Null/unset means
        // "Vaccine.pk" (the practice itself) — no referral fee applies. Set by whoever registers
        // the patient (doctor/manager/PA), defaults to null unless explicitly changed.
        // Plain scalar column, no EF navigation property — Agents is a MyISAM table with no
        // real FK constraint, and AgentController does its own explicit lookups/joins rather
        // than navigating Child.Agent, so a nav property here only risks EF's convention-based
        // FK discovery inventing a shadow column (it did: tried "ReferralAgentId", which
        // doesn't exist, and broke every query touching Childs with a 500).
        public long? AgentId { get; set; }
        public string CNIC { get; set; } = "";
        public bool? IsEPIDone { get; set; }
        public bool? IsVerified { get; set; }
        public bool? IsInactive { get; set; }
        public bool IsPAApprove { get; set; }
        public string Type { get; set; } = "";
        public string Nationality { get; set; } = "";
        public long ClinicId { get; set; }
        public virtual Clinic Clinic { get; set; } = null!;

        // Persisted "birthday WhatsApp wish already sent" status for the current year, shown as
        // a tick badge on birthday-alert.page.ts's WhatsApp icon. Annual, not one-time: the
        // frontend only treats the tick as "sent" if this timestamp falls within the current
        // year, so it naturally resets each birthday instead of needing a scheduled reset job.
        public DateTime? LastBirthdayAlertSentAt { get; set; }
        // Per-channel birthday stamps (LastBirthdayAlertSentAt = WhatsApp).
        public DateTime? BirthdayEmailSentAt { get; set; }
        public DateTime? BirthdaySmsSentAt { get; set; }
        public DateTime? BirthdayCallAt { get; set; }

        public long UserId { get; set; }
        public long? AddedByPaId { get; set; }
        // Set when this patient was self-registered by an agent from VacAgent (as opposed to
        // referred — see AgentId above, which tracks referral fee attribution independent of
        // who physically submitted the form). No nav property — same MyISAM/no-real-FK
        // reasoning as AgentId.
        public long? AddedByAgentId { get; set; }
        public DateTime? CreatedAt { get; set; }
        [JsonIgnore]
        public User User { get; set; } = null!;


        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Usage", "CA2227:CollectionPropertiesShouldBeReadOnly")]
        public virtual ICollection<FollowUp> FollowUps { get; set; }
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Usage", "CA2227:CollectionPropertiesShouldBeReadOnly")]
        public virtual ICollection<Schedule> Schedules { get; set; }

    }

}