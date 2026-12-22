using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using VaccineAPI.Models;

namespace VaccineAPI.Services
{
    // Online payment screenshots + daily Online match. Spec: ONLINE_PAYMENT_PROOF_SPEC.md (workspace root).
    // Nothing here moves money (rule 9). Every rule applies only from the doctor's StartDay (D6): earlier
    // payments get no status, are never listed, counted or matched. No paymentproofstart row = feature off.
    public static class PaymentProofService
    {
        public const int MaxBytes = 300 * 1024;
        public const int KeepDays = 7;

        // ---- start day ---------------------------------------------------------------------------------

        // The start day once it has come (PKT). A row dated in the future means "not yet": everything stays off,
        // so the owner can add tomorrow's row today without PAs being asked for photos early.
        public static DateTime? StartDay(Context db, long doctorId)
        {
            var d = db.PaymentProofStarts.AsNoTracking().Where(s => s.DoctorId == doctorId)
                      .Select(s => (DateTime?)s.StartDay).FirstOrDefault();
            return d.HasValue && d.Value.Date <= Pkt.Today() ? d : null;
        }

        // ---- picture checks ----------------------------------------------------------------------------

        // Real JPEG / PNG / WebP by magic bytes; null when not one of them.
        public static string? SniffMime(byte[] b)
        {
            if (b == null || b.Length < 12) return null;
            if (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return "image/jpeg";
            if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return "image/png";
            if (b[0] == 0x52 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x46
             && b[8] == 0x57 && b[9] == 0x45 && b[10] == 0x42 && b[11] == 0x50) return "image/webp";
            return null;
        }

        public static string Sha256Hex(byte[] b)
        {
            using var sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(b).Select(x => x.ToString("x2")));
        }

        // ---- which payments can take a picture ---------------------------------------------------------

        // Online, collected, given doses of the doctor's clinics, on or after the start day.
        public static IQueryable<Schedule> OnlineDoses(Context db, long doctorId, DateTime start) =>
            db.Schedules.Where(s => s.IsDone && s.IsPaymentCollected && s.PaymentMode == "Online"
                                 && s.GivenDate.HasValue && s.GivenDate.Value >= start
                                 && db.Childs.Any(c => c.Id == s.ChildId && db.Clinics.Any(cl => cl.Id == c.ClinicId && cl.DoctorId == doctorId)));

        public static IQueryable<DirectSale> OnlineSales(Context db, long doctorId, DateTime start) =>
            db.DirectSales.Where(d => d.DoctorId == doctorId && d.Status == 0 && d.IsPaymentCollected
                                   && d.PaymentMode == "Online" && d.SaleDate >= start);

        // A dose counts as confirmed when its invoice is (rule 6: no upload once confirmed).
        public static bool AnyDoseConfirmed(Context db, IEnumerable<Schedule> doses)
        {
            var invIds = doses.Where(s => s.InvoiceSubmissionId.HasValue).Select(s => s.InvoiceSubmissionId!.Value).Distinct().ToList();
            return invIds.Count > 0 && db.InvoiceSubmissions.Any(i => invIds.Contains(i.Id) && i.IsConfirmedByDoctor);
        }

        // ---- status of a payment -----------------------------------------------------------------------

        public sealed class Status
        {
            public string ProofStatus = "";      // Screenshot | NoScreenshot | Deleted | NewPhotoAsked
            public string? ProofId;
            public string? NewPhotoNote;
            public string? SamePictureAs;        // "<patient>, <dd MMM>" when the same picture is on another child's payment
            public bool Mixed;                   // a visit with both Cash and Online doses
        }

        // Current proof per schedule id / direct sale id (latest, still linked).
        private static Dictionary<long, PaymentProof> CurrentBy(Context db, List<long> ids, bool sales)
        {
            var links = sales
                ? db.PaymentProofLinks.AsNoTracking().Where(l => l.DirectSaleId.HasValue && ids.Contains(l.DirectSaleId.Value)).ToList()
                : db.PaymentProofLinks.AsNoTracking().Where(l => l.ScheduleId.HasValue && ids.Contains(l.ScheduleId.Value)).ToList();
            var proofIds = links.Select(l => l.ProofId).Distinct().ToList();
            var proofs = db.PaymentProofs.AsNoTracking().Where(p => proofIds.Contains(p.Id) && p.UnlinkedAt == null).ToList()
                           .ToDictionary(p => p.Id);
            var map = new Dictionary<long, PaymentProof>();
            foreach (var l in links)
            {
                long key = sales ? l.DirectSaleId!.Value : l.ScheduleId!.Value;
                if (!proofs.TryGetValue(l.ProofId, out var p)) continue;
                if (!map.TryGetValue(key, out var cur) || p.CreatedAt > cur.CreatedAt) map[key] = p;
            }
            return map;
        }

        // The same fingerprint on another child's payment (same doctor). Same child, same day = no warning.
        private static string? SameAs(Context db, PaymentProof p)
        {
            var other = db.PaymentProofs.AsNoTracking()
                .Where(o => o.DoctorId == p.DoctorId && o.Sha256 == p.Sha256 && o.Id != p.Id)
                .OrderBy(o => o.CreatedAt).ToList()
                .FirstOrDefault(o => o.ChildId != p.ChildId || Pkt.DayKey(o.CreatedAt) != Pkt.DayKey(p.CreatedAt));
            if (other == null) return null;
            string who = other.ChildId.HasValue
                ? (db.Childs.AsNoTracking().Where(c => c.Id == other.ChildId.Value).Select(c => c.Name).FirstOrDefault() ?? "another patient")
                : "a direct sale";
            return who + ", " + Pkt.Format(other.CreatedAt, "dd MMM");
        }

        private static Status FromProof(Context db, PaymentProof? p, bool mixed) => p == null
            ? new Status { ProofStatus = "NoScreenshot", Mixed = mixed }
            : new Status
            {
                ProofStatus = p.DeletedAt.HasValue ? "Deleted" : (p.NewPhotoAt.HasValue ? "NewPhotoAsked" : "Screenshot"),
                ProofId = p.Id, NewPhotoNote = p.NewPhotoAt.HasValue ? p.NewPhotoNote : null,
                SamePictureAs = SameAs(db, p), Mixed = mixed,
            };

        // Status per invoice id and per direct-sale bill for the doctor's reconciliation page.
        public static (Dictionary<long, Status> invoices, Dictionary<string, Status> sales) StatusesForDoctor(Context db, long doctorId)
        {
            var invoices = new Dictionary<long, Status>();
            var sales = new Dictionary<string, Status>();
            var start = StartDay(db, doctorId);
            if (!start.HasValue) return (invoices, sales);

            var doses = OnlineDoses(db, doctorId, start.Value).Where(s => s.InvoiceSubmissionId.HasValue).AsNoTracking().ToList();
            var invIds = doses.Select(s => s.InvoiceSubmissionId!.Value).Distinct().ToList();
            var cashInvIds = db.Schedules.AsNoTracking()
                .Where(s => s.InvoiceSubmissionId.HasValue && invIds.Contains(s.InvoiceSubmissionId.Value)
                         && s.IsDone && s.IsPaymentCollected && s.PaymentMode != "Online")
                .Select(s => s.InvoiceSubmissionId!.Value).Distinct().ToList().ToHashSet();
            var byDose = CurrentBy(db, doses.Select(s => s.Id).ToList(), false);
            foreach (var g in doses.GroupBy(s => s.InvoiceSubmissionId!.Value))
            {
                var p = g.Select(s => byDose.TryGetValue(s.Id, out var x) ? x : null).Where(x => x != null)
                         .OrderByDescending(x => x!.CreatedAt).FirstOrDefault();
                invoices[g.Key] = FromProof(db, p, cashInvIds.Contains(g.Key));
            }

            var saleRows = OnlineSales(db, doctorId, start.Value).AsNoTracking().ToList();
            var bySale = CurrentBy(db, saleRows.Select(d => d.Id).ToList(), true);
            foreach (var g in saleRows.GroupBy(d => d.SaleBillNo ?? ("id-" + d.Id)))
            {
                var p = g.Select(d => bySale.TryGetValue(d.Id, out var x) ? x : null).Where(x => x != null)
                         .OrderByDescending(x => x!.CreatedAt).FirstOrDefault();
                sales[g.Key] = FromProof(db, p, false);
            }
            return (invoices, sales);
        }

        // ---- PA: what still needs a photo ---------------------------------------------------------------

        public sealed class Needed
        {
            public string Kind = "";               // Visit | DirectSale
            public long? ChildId;
            public string Name = "";
            public string Day = "";                // yyyy-MM-dd (PKT calendar day)
            public decimal Amount;
            public List<long> ScheduleIds = new List<long>();
            public string? SaleBillNo;
            public bool HasPhoto;
            public string? ProofId;
            public string Doses = "";
            public bool NewPhotoAsked;             // the doctor rejected the last picture
            public string? NewPhotoNote;           // the doctor's note with it (optional)
        }

        // Online payments this PA collected from the start day: those still needing a photo (not yet
        // confirmed), plus those that got one in the last 7 days.
        public static List<Needed> ForPa(Context db, long doctorId, long paId)
        {
            var list = new List<Needed>();
            var start = StartDay(db, doctorId);
            if (!start.HasValue) return list;
            var recent = DateTime.UtcNow.AddDays(-KeepDays);

            var doses = OnlineDoses(db, doctorId, start.Value).Where(s => s.PaymentCollectorPaId == paId).AsNoTracking().ToList();
            var invIds = doses.Where(s => s.InvoiceSubmissionId.HasValue).Select(s => s.InvoiceSubmissionId!.Value).Distinct().ToList();
            var confirmed = db.InvoiceSubmissions.AsNoTracking().Where(i => invIds.Contains(i.Id) && i.IsConfirmedByDoctor)
                              .Select(i => i.Id).ToList().ToHashSet();
            // Invoice total (visit fee included), the same figure the doctor's reconciliation page and the
            // daily Online match use. Doses with no invoice fall back to their own price.
            var invTotals = db.InvoiceSubmissions.AsNoTracking().Where(i => invIds.Contains(i.Id))
                              .Select(i => new { i.Id, i.TotalAmount }).ToList().ToDictionary(i => i.Id, i => i.TotalAmount);
            var byDose = CurrentBy(db, doses.Select(s => s.Id).ToList(), false);
            var childIds = doses.Select(s => s.ChildId).Distinct().ToList();
            var names = db.Childs.AsNoTracking().Where(c => childIds.Contains(c.Id)).ToDictionary(c => c.Id, c => c.Name);
            var doseIds = doses.Select(s => s.DoseId).Distinct().ToList();
            var doseNames = db.Doses.AsNoTracking().Where(d => doseIds.Contains(d.Id)).ToDictionary(d => d.Id, d => d.Name);

            foreach (var g in doses.GroupBy(s => new { s.ChildId, Day = s.GivenDate!.Value.Date }))
            {
                var p = g.Select(s => byDose.TryGetValue(s.Id, out var x) ? x : null).Where(x => x != null)
                         .OrderByDescending(x => x!.CreatedAt).FirstOrDefault();
                bool isConfirmed = g.Any(s => s.InvoiceSubmissionId.HasValue && confirmed.Contains(s.InvoiceSubmissionId.Value));
                var asked = p != null && p.NewPhotoAt.HasValue ? p : null;
                if (asked != null) p = null;   // the doctor asked for a new photo
                bool show = p == null ? !isConfirmed : p.CreatedAt >= recent;
                if (!show) continue;
                list.Add(new Needed
                {
                    Kind = "Visit", ChildId = g.Key.ChildId,
                    Name = names.TryGetValue(g.Key.ChildId, out var n) ? n : "",
                    Day = g.Key.Day.ToString("yyyy-MM-dd"),
                    Amount = VisitAmount(g, invTotals),
                    ScheduleIds = g.Select(s => s.Id).ToList(),
                    HasPhoto = p != null, ProofId = p == null ? null : p.Id,
                    Doses = string.Join(", ", g.Select(s => doseNames.TryGetValue(s.DoseId, out var dn) ? dn : "").Where(x => x != "")),
                    NewPhotoAsked = asked != null, NewPhotoNote = asked?.NewPhotoNote,
                });
            }

            var saleRows = OnlineSales(db, doctorId, start.Value).Where(d => d.PaymentCollectorPaId == paId).AsNoTracking().ToList();
            var bySale = CurrentBy(db, saleRows.Select(d => d.Id).ToList(), true);
            foreach (var g in saleRows.GroupBy(d => d.SaleBillNo ?? ("id-" + d.Id)))
            {
                var p = g.Select(d => bySale.TryGetValue(d.Id, out var x) ? x : null).Where(x => x != null)
                         .OrderByDescending(x => x!.CreatedAt).FirstOrDefault();
                bool isConfirmed = g.Any(d => d.IsConfirmedByDoctor);
                var asked = p != null && p.NewPhotoAt.HasValue ? p : null;
                if (asked != null) p = null;   // the doctor asked for a new photo
                bool show = p == null ? !isConfirmed : p.CreatedAt >= recent;
                if (!show || g.First().SaleBillNo == null) continue;
                list.Add(new Needed
                {
                    Kind = "DirectSale", Name = g.First().ClientName ?? "Direct sale",
                    Day = g.First().SaleDate.ToString("yyyy-MM-dd"),
                    Amount = g.Sum(d => d.TotalSaleValue), SaleBillNo = g.First().SaleBillNo,
                    HasPhoto = p != null, ProofId = p == null ? null : p.Id,
                    NewPhotoAsked = asked != null, NewPhotoNote = asked?.NewPhotoNote,
                });
            }
            return list.OrderBy(x => x.HasPhoto).ThenByDescending(x => x.Day).ToList();
        }

        // A visit's amount for the PA's photo list: each distinct invoice's total once, plus the price of
        // any dose that has no invoice yet.
        public static decimal VisitAmount(IEnumerable<Schedule> doses, IReadOnlyDictionary<long, decimal> invTotals)
        {
            decimal total = 0m;
            var seen = new HashSet<long>();
            foreach (var s in doses)
            {
                if (s.InvoiceSubmissionId.HasValue && invTotals.TryGetValue(s.InvoiceSubmissionId.Value, out var t))
                {
                    if (seen.Add(s.InvoiceSubmissionId.Value)) total += t;
                }
                else total += s.Amount ?? 0m;
            }
            return total;
        }

        // ---- daily Online match ------------------------------------------------------------------------

        public sealed class DayTotal
        {
            public DateTime Day;
            public decimal Total;
            public int Count;
            public Dictionary<string, int> ByPa = new Dictionary<string, int>();
        }

        // Online total per PKT day, as the reconciliation page counts it: invoices (visit fee included)
        // collected by a PA with mode Online, plus Online direct sales collected by a PA.
        public static Dictionary<DateTime, DayTotal> OnlineTotals(Context db, long doctorId, DateTime from, DateTime toExclusive)
        {
            var inv = db.InvoiceSubmissions.AsNoTracking()
                .Where(i => i.DoctorId == doctorId && i.PaId.HasValue && i.PaymentMode == "Online"
                         && i.InvoiceStatus != "Cancelled" && i.InvoiceStatus != "UngiveReversal"
                         && i.InvoiceDate >= from && i.InvoiceDate < toExclusive)
                .Select(i => new { Day = i.InvoiceDate.Date, Amt = i.TotalAmount, Pa = i.PaId!.Value }).ToList();
            var ds = db.DirectSales.AsNoTracking()
                .Where(d => d.DoctorId == doctorId && d.Status == 0 && d.IsPaymentCollected && d.PaymentCollectorPaId.HasValue
                         && d.PaymentMode == "Online" && d.SaleDate >= from && d.SaleDate < toExclusive)
                .Select(d => new { Day = d.SaleDate.Date, Amt = d.TotalSaleValue, Pa = d.PaymentCollectorPaId!.Value, Bill = d.SaleBillNo }).ToList();
            var paIds = inv.Select(x => x.Pa).Concat(ds.Select(x => x.Pa)).Distinct().ToList();
            var paNames = db.PersonalAssistant.AsNoTracking().Where(p => paIds.Contains(p.Id)).ToDictionary(p => p.Id, p => p.Name);

            var map = new Dictionary<DateTime, DayTotal>();
            DayTotal At(DateTime d) { if (!map.TryGetValue(d, out var t)) map[d] = t = new DayTotal { Day = d }; return t; }
            void Add(DayTotal t, long pa) { var n = paNames.TryGetValue(pa, out var x) ? x : "PA"; t.ByPa[n] = (t.ByPa.TryGetValue(n, out var c) ? c : 0) + 1; t.Count++; }
            foreach (var x in inv) { var t = At(x.Day); t.Total += x.Amt; Add(t, x.Pa); }
            foreach (var g in ds.GroupBy(x => new { x.Day, Key = x.Bill ?? "" }))
            {
                var t = At(g.Key.Day); t.Total += g.Sum(x => x.Amt); Add(t, g.First().Pa);
            }
            return map;
        }
    }
}
