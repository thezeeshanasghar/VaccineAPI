using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace VaccineAPI.Models
{
    // A doctor asked for their account to be deleted; the super admin approves it.
    // Spec: DOCTOR_SIGNUP_DELETE_SPEC.md. Holds no personal details. Instants are UTC.
    [Table("doctordeletionrequests")]
    public class DoctorDeletionRequest
    {
        public const string Pending = "Pending", Cancelled = "Cancelled", Done = "Done";

        public long Id { get; set; }
        public long DoctorId { get; set; }
        [MaxLength(20)] public string Status { get; set; } = Pending;
        public DateTime RequestedAt { get; set; }
        public DateTime DueAt { get; set; }
        public DateTime? ClosedAt { get; set; }
        public long? ClosedByUserId { get; set; }
    }
}
