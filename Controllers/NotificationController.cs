using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AutoMapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using VaccineAPI.ModelDTO;
using VaccineAPI.Models;

namespace VaccineAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class NotificationController : ControllerBase
    {
        private readonly Context _db;
        private readonly IMapper _mapper;

        public NotificationController(Context context, IMapper mapper)
        {
            _db = context;
            _mapper = mapper;
        }

        [Owns(OwnerKind.UserSelf, "userId")]
        [HttpGet("parent/{userId}")]
        public async Task<Response<IEnumerable<NotificationDTO>>> GetByParent(long userId)
        {
            try
            {
                var notifications = await _db.Notifications.AsNoTracking()
                    .Where(n => n.RecipientType == "PARENT" && n.RecipientId == userId)
                    .OrderByDescending(n => n.Id)
                    .ToListAsync();

                var dtos = _mapper.Map<List<NotificationDTO>>(notifications);
                return new Response<IEnumerable<NotificationDTO>>(true, null, dtos);
            }
            catch (Exception ex)
            {
                return new Response<IEnumerable<NotificationDTO>>(false, $"An error occurred: {ex.Message}", null);
            }
        }

        [HttpPut("{notifId}/read")]
        public async Task<Response<object>> MarkRead(long notifId)
        {
            try
            {
                var notification = await _db.Notifications.FirstOrDefaultAsync(n => n.Id == notifId);
                if (notification == null)
                {
                    return new Response<object>(false, "Notification not found.", null);
                }

                notification.IsRead = true;
                notification.ReadAt = DateTime.UtcNow;
                await _db.SaveChangesAsync();

                return new Response<object>(true, "Marked as read.", null);
            }
            catch (Exception ex)
            {
                return new Response<object>(false, $"An error occurred: {ex.Message}", null);
            }
        }

        [Owns(OwnerKind.UserSelf, "userId")]
        [HttpPut("parent/{userId}/read-all")]
        public async Task<Response<object>> MarkAllReadParent(long userId)
        {
            try
            {
                var unread = await _db.Notifications
                    .Where(n => n.RecipientType == "PARENT" && n.RecipientId == userId && !n.IsRead)
                    .ToListAsync();

                foreach (var n in unread)
                {
                    n.IsRead = true;
                    n.ReadAt = DateTime.UtcNow;
                }

                await _db.SaveChangesAsync();
                return new Response<object>(true, "All notifications marked as read.", null);
            }
            catch (Exception ex)
            {
                return new Response<object>(false, $"An error occurred: {ex.Message}", null);
            }
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Doctor, "doctorId")]
        [HttpGet("doctor/{doctorId}")]
        public async Task<Response<IEnumerable<NotificationDTO>>> GetByDoctor(long doctorId)
        {
            try
            {
                var notifications = await _db.Notifications.AsNoTracking()
                    .Where(n => n.RecipientType == "DOCTOR" && n.RecipientId == doctorId)
                    .OrderByDescending(n => n.Id)
                    .ToListAsync();

                var dtos = _mapper.Map<List<NotificationDTO>>(notifications);
                await AttachRefusalStatus(doctorId, dtos);
                return new Response<IEnumerable<NotificationDTO>>(true, null, dtos);
            }
            catch (Exception ex)
            {
                return new Response<IEnumerable<NotificationDTO>>(false, $"An error occurred: {ex.Message}", null);
            }
        }

        // A PaRefusal notification stores no refusal id. RequestRefusal writes the refusal and the
        // notification in the same request, so the refusal for the same doctor + child whose
        // RequestedAt is closest to the notification's CreatedAt (within a minute) is the one.
        private async Task AttachRefusalStatus(long doctorId, List<NotificationDTO> dtos)
        {
            var refusalNotifs = dtos.Where(d => d.Type == "PaRefusal" && d.ChildId.HasValue).ToList();
            if (refusalNotifs.Count == 0) return;

            var childIds = refusalNotifs.Select(d => d.ChildId!.Value).Distinct().ToList();
            var refusals = await _db.VaccineRefusals.AsNoTracking()
                .Where(r => r.DoctorId == doctorId && childIds.Contains(r.ChildId))
                .ToListAsync();
            // A report left Pending on an assignment that has ended is not waiting for the doctor any more.
            var waitingAsgIds = refusals.Where(r => r.Status == "Pending").Select(r => r.AssignmentId).Distinct().ToList();
            var openAsgIds = waitingAsgIds.Count == 0 ? new List<long>()
                : await _db.PAAssignments.Where(a => waitingAsgIds.Contains(a.Id) && !a.IsCancelled).Select(a => a.Id).ToListAsync();

            foreach (var n in refusalNotifs)
            {
                var match = refusals
                    .Where(r => r.ChildId == n.ChildId!.Value
                                && Math.Abs((r.RequestedAt - n.CreatedAt).TotalSeconds) <= 60)
                    .OrderBy(r => Math.Abs((r.RequestedAt - n.CreatedAt).TotalSeconds))
                    .FirstOrDefault();
                if (match == null) continue;
                n.RefusalStatus = match.Status == "Pending" && !openAsgIds.Contains(match.AssignmentId)
                    ? VaccineAPI.Services.VisitFollowThrough.RefusalClosed : match.Status;
                n.RefusalResolvedAt = match.ResolvedAt;
            }
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Doctor, "doctorId")]
        [HttpGet("doctor/{doctorId}/unread-count")]
        public async Task<Response<int>> GetUnreadCount(long doctorId)
        {
            try
            {
                var count = await _db.Notifications.CountAsync(
                    n => n.RecipientType == "DOCTOR" && n.RecipientId == doctorId && !n.IsRead);

                return new Response<int>(true, null, count);
            }
            catch (Exception ex)
            {
                return new Response<int>(false, $"An error occurred: {ex.Message}", 0);
            }
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Doctor, "doctorId")]
        [HttpPut("doctor/{doctorId}/read-all")]
        public async Task<Response<object>> MarkAllReadDoctor(long doctorId)
        {
            try
            {
                var unread = await _db.Notifications
                    .Where(n => n.RecipientType == "DOCTOR" && n.RecipientId == doctorId && !n.IsRead)
                    .ToListAsync();

                foreach (var n in unread)
                {
                    n.IsRead = true;
                    n.ReadAt = DateTime.UtcNow;
                }

                await _db.SaveChangesAsync();
                return new Response<object>(true, "All notifications marked as read.", null);
            }
            catch (Exception ex)
            {
                return new Response<object>(false, $"An error occurred: {ex.Message}", null);
            }
        }
    }
}
