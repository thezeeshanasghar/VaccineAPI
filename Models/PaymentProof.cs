using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace VaccineAPI.Models
{
    // Online payment screenshots and the daily Online match. Spec: ONLINE_PAYMENT_PROOF_SPEC.md (workspace root).
    // Tables made by add_payment_proof_tables.sql. Instants are UTC; Day / StartDay are PKT calendar dates.

    // One row per uploaded picture. Never holds the bytes (see PaymentProofImage).
    [Table("paymentproof")]
    public class PaymentProof
    {
        [Key, MaxLength(36)] public string Id { get; set; } = "";
        public long DoctorId { get; set; }
        public long PaId { get; set; }
        public long? ChildId { get; set; }
        [MaxLength(20)] public string Mime { get; set; } = "";
        public int SizeBytes { get; set; }
        [MaxLength(64)] public string Sha256 { get; set; } = "";
        [MaxLength(30)] public string? ClientVersion { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime DeleteAfter { get; set; }
        public DateTime? DeletedAt { get; set; }
        public DateTime? NewPhotoAt { get; set; }
        public long? NewPhotoByUserId { get; set; }
        [MaxLength(255)] public string? NewPhotoNote { get; set; }
        public DateTime? UnlinkedAt { get; set; }
        // Typed by the PA from the receipt, once. Null = not typed (old app versions, pictures before this).
        public decimal? ReceiptAmount { get; set; }
    }

    // The picture bytes, alone in their own table; the row is deleted after 7 days.
    [Table("paymentproofimage")]
    public class PaymentProofImage
    {
        [Key, MaxLength(36)] public string ProofId { get; set; } = "";
        public byte[] Bytes { get; set; } = Array.Empty<byte>();
    }

    // Which payments a picture covers: dose rows of one or several patients paid in one transfer
    // (ONE_RECEIPT_SEVERAL_PATIENTS_SPEC.md), or rows of one direct sale. Exactly one id set.
    [Table("paymentprooflink")]
    public class PaymentProofLink
    {
        public long Id { get; set; }
        [MaxLength(36)] public string ProofId { get; set; } = "";
        public long? ScheduleId { get; set; }
        public long? DirectSaleId { get; set; }
        // The doctor took this patient off the transfer. The row stays so the same picture cannot put the patient back.
        public DateTime? SeparatedAt { get; set; }
    }

    // Daily Online match: one per doctor per finished day, final.
    [Table("onlinematch")]
    public class OnlineMatch
    {
        public long Id { get; set; }
        public long DoctorId { get; set; }
        [Column(TypeName = "date")] public DateTime Day { get; set; }
        public decimal RecordedTotal { get; set; }
        public decimal BankAmount { get; set; }
        public decimal Difference { get; set; }
        [MaxLength(255)] public string? Reason { get; set; }
        public long ByUserId { get; set; }
        public DateTime At { get; set; }
    }

    // Start day per doctor. No row = the feature is off for that doctor.
    [Table("paymentproofstart")]
    public class PaymentProofStart
    {
        [Key, DatabaseGenerated(DatabaseGeneratedOption.None)] public long DoctorId { get; set; }
        [Column(TypeName = "date")] public DateTime StartDay { get; set; }
        public DateTime SetAt { get; set; }
    }
}
