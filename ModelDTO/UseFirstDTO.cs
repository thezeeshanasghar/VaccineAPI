using System;

namespace VaccineAPI.ModelDTO
{
    // POST /api/stock/use-first — doctor pins / un-pins one lot (BatchLot + Expiry day) of a brand at a clinic.
    public class UseFirstDTO
    {
        public long DoctorId { get; set; }
        public long? PaId { get; set; }
        public long ClinicId { get; set; }
        public long BrandId { get; set; }
        public string? BatchLot { get; set; }
        public DateTime? Expiry { get; set; }
        public bool On { get; set; }
    }
}
