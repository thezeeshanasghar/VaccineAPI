using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VaccineAPI.Models;

namespace VaccineAPI.Services
{
    // The parent app used to double-submit a booking (twins 162/163/164, 2026-12-01). Pending rows for
    // the same child, type and preferred day are the same request: once one of them is confirmed or
    // cancelled, the others are closed quietly as Dismissed (no parent notification). Caller saves.
    public static class BookingTwins
    {
        public static async Task DismissPendingTwins(Context db, Booking handled)
        {
            var day = DayOf(handled);
            var candidates = await db.Bookings
                .Where(b => b.ChildId == handled.ChildId && b.Type == handled.Type
                            && b.Status == "Pending" && b.Id != handled.Id)
                .ToListAsync();
            foreach (var t in candidates.Where(b => DayOf(b) == day))
            {
                t.Status = "Dismissed";
                t.DoctorComment = "Duplicate of booking #" + handled.Id;
                t.UpdatedAt = DateTime.UtcNow;
            }
        }

        private static DateTime? DayOf(Booking b) =>
            b.PreferredDate.HasValue ? b.PreferredDate.Value.Date : (DateTime?)null;
    }
}
