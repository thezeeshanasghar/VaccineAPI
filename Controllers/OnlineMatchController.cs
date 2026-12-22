using System;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using VaccineAPI.Models;
using VaccineAPI.Services;

namespace VaccineAPI.Controllers
{
    // Daily Online match: the doctor types what all bank and wallet accounts received for a finished day.
    // Spec: ONLINE_PAYMENT_PROOF_SPEC.md 4.1 and rule 7.10. Doctor login with a token only, whatever Auth:Mode says.
    // Days before the doctor's StartDay are never shown or matched (D6).
    [Route("api/[controller]")]
    [ApiController]
    public class OnlineMatchController : ControllerBase
    {
        private readonly Context _db;
        public OnlineMatchController(Context db) { _db = db; }

        public class MatchDTO
        {
            public string? Day { get; set; }          // yyyy-MM-dd, PKT
            public decimal? BankAmount { get; set; }
            public string? Reason { get; set; }
        }

        private AuthIdentity? Doctor()
        {
            var id = AuthContext.Current;
            return id != null && id.Role == "DOCTOR" && id.DoctorId.HasValue ? id : null;
        }

        // GET /api/OnlineMatch : unmatched finished days (oldest first) and the last 14 matched days.
        [HttpGet]
        public IActionResult Get()
        {
            var cur = AuthContext.Current;
            if (cur == null) return StatusCode(401, new { IsSuccess = false, Unauthorized = true, Message = "Session expired. Please sign in again." });
            var id = Doctor();
            if (id == null) return StatusCode(403, new { IsSuccess = false, Message = "You do not have access to this." });
            long doctorId = id.DoctorId!.Value;
            Response.Headers["Cache-Control"] = "no-store";

            var start = PaymentProofService.StartDay(_db, doctorId);
            if (!start.HasValue)
                return Ok(new { IsSuccess = true, ResponseData = new { Enabled = false, Open = new object[0], Matched = new object[0] } });

            var today = Pkt.Today();
            var totals = PaymentProofService.OnlineTotals(_db, doctorId, start.Value, today.AddDays(1));
            var matches = _db.OnlineMatches.AsNoTracking().Where(m => m.DoctorId == doctorId && m.Day >= start.Value).ToList()
                             .ToDictionary(m => m.Day.Date);

            var open = totals.Values.Where(t => t.Day < today && !matches.ContainsKey(t.Day) && t.Total > 0)
                .OrderBy(t => t.Day)
                .Select(t => new { Day = t.Day.ToString("yyyy-MM-dd"), Recorded = t.Total, t.Count, ByPa = t.ByPa.Select(kv => new { Pa = kv.Key, Count = kv.Value }) })
                .ToList();
            var matched = matches.Values.OrderByDescending(m => m.Day).Take(14).Select(m =>
            {
                decimal now = totals.TryGetValue(m.Day.Date, out var t) ? t.Total : 0m;
                return new
                {
                    Day = m.Day.ToString("yyyy-MM-dd"), m.RecordedTotal, m.BankAmount, m.Difference, m.Reason,
                    AfterMatch = now - m.RecordedTotal,    // Online recorded for that day after it was matched
                    At = Pkt.Iso(m.At),
                };
            }).ToList();
            var todayTotal = totals.TryGetValue(today, out var tt) ? tt.Total : 0m;

            return Ok(new { IsSuccess = true, ResponseData = new { Enabled = true, StartDay = start.Value.ToString("yyyy-MM-dd"), Today = new { Day = today.ToString("yyyy-MM-dd"), Recorded = todayTotal }, Open = open, Matched = matched } });
        }

        // POST /api/OnlineMatch : save the match for one finished day. Final, no undo.
        [HttpPost]
        public IActionResult Post([FromBody] MatchDTO dto)
        {
            var cur = AuthContext.Current;
            if (cur == null) return StatusCode(401, new { IsSuccess = false, Unauthorized = true, Message = "Session expired. Please sign in again." });
            var id = Doctor();
            if (id == null) return StatusCode(403, new { IsSuccess = false, Message = "You do not have access to this." });
            long doctorId = id.DoctorId!.Value;

            var start = PaymentProofService.StartDay(_db, doctorId);
            if (!start.HasValue) return Ok(new { IsSuccess = false, Message = "The Online match is not switched on yet." });
            if (dto == null || !DateTime.TryParseExact(dto.Day ?? "", "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var day))
                return Ok(new { IsSuccess = false, Message = "Choose a day." });
            if (!dto.BankAmount.HasValue || dto.BankAmount.Value < 0)
                return Ok(new { IsSuccess = false, Message = "Type what the bank and wallet accounts received." });
            if (day < start.Value) return Ok(new { IsSuccess = false, Message = "This day is before the Online match started." });
            if (day >= Pkt.Today()) return Ok(new { IsSuccess = false, Message = "A day can be matched once it is over." });
            if (_db.OnlineMatches.Any(m => m.DoctorId == doctorId && m.Day == day))
                return Ok(new { IsSuccess = false, Message = "This day is already matched." });

            var totals = PaymentProofService.OnlineTotals(_db, doctorId, day, day.AddDays(1));
            decimal recorded = totals.TryGetValue(day, out var t) ? t.Total : 0m;
            decimal bank = Math.Round(dto.BankAmount.Value, 2);
            decimal diff = bank - recorded;
            string reason = (dto.Reason ?? "").Trim();
            if (diff != 0 && reason.Length == 0)
                return Ok(new { IsSuccess = false, Message = "The amounts differ by Rs " + Math.Abs(diff).ToString("N0") + ". Write the reason." });
            if (reason.Length > 255) reason = reason.Substring(0, 255);

            _db.OnlineMatches.Add(new OnlineMatch
            {
                DoctorId = doctorId, Day = day, RecordedTotal = recorded, BankAmount = bank, Difference = diff,
                Reason = reason.Length == 0 ? null : reason, ByUserId = id.UserId, At = DateTime.UtcNow,
            });
            FinancialAudit.Stamp(_db, "OnlineMatch", doctorId: doctorId, amount: bank,
                detail: new { day = day.ToString("yyyy-MM-dd"), recorded, bank, difference = diff, reason });
            try { _db.SaveChanges(); }
            catch (DbUpdateException) { return Ok(new { IsSuccess = false, Message = "This day is already matched." }); }

            return Ok(new
            {
                IsSuccess = true,
                Message = diff == 0 ? "Matched" : "Matched with difference Rs " + diff.ToString("N0"),
                ResponseData = new { Day = day.ToString("yyyy-MM-dd"), RecordedTotal = recorded, BankAmount = bank, Difference = diff },
            });
        }
    }
}
