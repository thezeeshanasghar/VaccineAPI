using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace VaccineAPI.Models
{
    // One row per minimum-age floor decision (SCHEDULE_MINAGE_FLOOR_SPEC.md). Created by
    // add_schedule_minage_floor_log.sql. Written only by MinAgeFloor with raw SQL (never through
    // SaveChanges), so a missing table can never fail a give, reschedule or registration.
    [Table("schedule_minage_floor_log")]
    public class ScheduleMinAgeFloorLog
    {
        [Key]
        public long Id { get; set; }
        [MaxLength(20)]
        public string Path { get; set; } = "";
        [MaxLength(10)]
        public string Kind { get; set; } = "";
        public long ChildId { get; set; }
        public long DoseId { get; set; }
        public long ScheduleId { get; set; }
        public DateTime OldDate { get; set; }
        public DateTime GapDate { get; set; }
        public DateTime AgeDate { get; set; }
        public DateTime WrittenDate { get; set; }
        public bool FlagOn { get; set; }
        public DateTime CreatedAt { get; set; }
    }
}
