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

        // Receipt against invoices (ONE_RECEIPT_SEVERAL_PATIENTS_SPEC.md T4): bank charges and rounding are not a difference.
        public const decimal ShortLimit = 10m, OverLimit = 100m;
        public const decimal MaxReceipt = 9_999_999m;

        // One change at a time per doctor: upload, same transfer, separate, new photo and confirm all read a payment and
        // then change it. The API is a single process (same pattern as DoctorUngive).
        private static readonly object[] Locks = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();
        public static object LockFor(long doctorId) => Locks[(int)(Math.Abs(doctorId) % Locks.Length)];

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

        // ---- transfers ---------------------------------------------------------------------------------

        // One patient of a transfer (or the client of a direct sale).
        public sealed class Part
        {
            public long? ChildId;
            public string Name = "";
            public decimal Amount;
            public List<long> InvoiceIds = new List<long>();
            public bool MissingInvoice;          // a dose with no invoice yet
            public bool Confirmed;               // every invoice (or the sale) confirmed
        }

        // One picture and every payment it covers. Worked out when read, so an ungive or an invoice edit counts at once.
        public sealed class Transfer
        {
            public PaymentProof Proof = null!;
            public bool IsSale;
            public HashSet<DateTime> Days = new HashSet<DateTime>();
            public List<Part> Parts = new List<Part>();
            public bool Mixed;                   // a visit with both Cash and Online doses: no amount check
            public bool AnyConfirmed;
            public decimal Total => Parts.Sum(p => p.Amount);
            public decimal? Difference => Mixed || !Proof.ReceiptAmount.HasValue ? (decimal?)null : Proof.ReceiptAmount.Value - Total;
            public string? Verdict => Mixed ? null : PaymentProofService.Verdict(Proof.ReceiptAmount, Total);
            public string Names => Parts.Count == 0 ? "" : Parts[0].Name + (Parts.Count > 1 ? " + " + (Parts.Count - 1) + " more" : "");
            public bool HasPicture => Proof.DeletedAt == null && Proof.NewPhotoAt == null;
        }

        // Covered | Short | Over | NotTyped
        public static string Verdict(decimal? receipt, decimal total)
        {
            if (!receipt.HasValue) return "NotTyped";
            var diff = receipt.Value - total;
            return diff < -ShortLimit ? "Short" : diff > OverLimit ? "Over" : "Covered";
        }

        private sealed class InvoiceInfo { public decimal Total; public bool Confirmed; public bool Mixed; }

        private static Dictionary<long, InvoiceInfo> InvoicesOf(Context db, IEnumerable<Schedule> doses)
        {
            var ids = doses.Where(s => s.InvoiceSubmissionId.HasValue).Select(s => s.InvoiceSubmissionId!.Value).Distinct().ToList();
            var mixed = db.Schedules.AsNoTracking()
                .Where(s => s.InvoiceSubmissionId.HasValue && ids.Contains(s.InvoiceSubmissionId.Value)
                         && s.IsDone && s.IsPaymentCollected && s.PaymentMode != "Online")
                .Select(s => s.InvoiceSubmissionId!.Value).Distinct().ToList().ToHashSet();
            // A cancelled invoice has no money behind it: its doses count by their own price.
            return db.InvoiceSubmissions.AsNoTracking().Where(i => ids.Contains(i.Id) && i.InvoiceStatus != "Cancelled")
                .Select(i => new { i.Id, i.TotalAmount, i.IsConfirmedByDoctor }).ToList()
                .ToDictionary(i => i.Id, i => new InvoiceInfo { Total = i.TotalAmount, Confirmed = i.IsConfirmedByDoctor, Mixed = mixed.Contains(i.Id) });
        }

        // The transfers behind these doses: proof id -> transfer. byDose = current proof per dose.
        private static Dictionary<string, Transfer> VisitTransfers(Context db, List<Schedule> doses, Dictionary<long, PaymentProof> byDose,
            Dictionary<long, InvoiceInfo> invoices)
        {
            var map = new Dictionary<string, Transfer>();
            var covered = doses.Where(s => byDose.ContainsKey(s.Id)).ToList();
            if (covered.Count == 0) return map;
            var childIds = covered.Select(s => s.ChildId).Distinct().ToList();
            var names = db.Childs.AsNoTracking().Where(c => childIds.Contains(c.Id)).Select(c => new { c.Id, c.Name }).ToList()
                          .ToDictionary(c => c.Id, c => c.Name ?? "");
            var totals = invoices.ToDictionary(i => i.Key, i => i.Value.Total);
            foreach (var g in covered.GroupBy(s => byDose[s.Id].Id))
            {
                var t = new Transfer { Proof = byDose[g.First().Id] };
                foreach (var s in g) t.Days.Add(s.GivenDate!.Value.Date);
                // The first patient of the picture first, then the others by dose id.
                foreach (var c in g.OrderBy(s => s.Id).GroupBy(s => s.ChildId).OrderBy(c => c.Key == t.Proof.ChildId ? 0 : 1))
                {
                    var inv = c.Where(s => s.InvoiceSubmissionId.HasValue && invoices.ContainsKey(s.InvoiceSubmissionId.Value))
                               .Select(s => s.InvoiceSubmissionId!.Value).Distinct().ToList();
                    var missing = c.Any(s => !s.InvoiceSubmissionId.HasValue || !invoices.ContainsKey(s.InvoiceSubmissionId.Value));
                    t.Parts.Add(new Part
                    {
                        ChildId = c.Key, Name = names.TryGetValue(c.Key, out var n) ? n : "",
                        Amount = VisitAmount(c, totals), InvoiceIds = inv, MissingInvoice = missing,
                        Confirmed = !missing && inv.All(i => invoices[i].Confirmed),
                    });
                    if (inv.Any(i => invoices[i].Mixed)) t.Mixed = true;
                    if (inv.Any(i => invoices[i].Confirmed)) t.AnyConfirmed = true;
                }
                map[t.Proof.Id] = t;
            }
            return map;
        }

        // The transfer of one picture as it stands now; null when it covers no Online visit any more (or is a direct sale).
        public static Transfer? VisitTransferOf(Context db, long doctorId, string proofId)
        {
            var start = StartDay(db, doctorId);
            if (!start.HasValue) return null;
            var ids = db.PaymentProofLinks.AsNoTracking().Where(l => l.ProofId == proofId && l.ScheduleId.HasValue && l.SeparatedAt == null).Select(l => l.ScheduleId!.Value).ToList();
            if (ids.Count == 0) return null;
            var doses = OnlineDoses(db, doctorId, start.Value).Where(s => ids.Contains(s.Id)).AsNoTracking().ToList();
            var byDose = CurrentBy(db, doses.Select(s => s.Id).ToList(), false);
            return VisitTransfers(db, doses, byDose, InvoicesOf(db, doses)).TryGetValue(proofId, out var t) ? t : null;
        }

        // Another picture by the same PA, same day, same amount (receipt or invoices): shown side by side (T6).
        public static bool ToCompare(Transfer a, Transfer b)
        {
            if (a.Proof.Id == b.Proof.Id || a.Proof.PaId != b.Proof.PaId || !a.HasPicture || !b.HasPicture || !a.Days.Overlaps(b.Days)) return false;
            if (Math.Round(a.Total) == Math.Round(b.Total)) return true;
            return a.Proof.ReceiptAmount.HasValue && b.Proof.ReceiptAmount.HasValue
                && Math.Round(a.Proof.ReceiptAmount.Value) == Math.Round(b.Proof.ReceiptAmount.Value);
        }

        // These patients get another picture instead of this one (a new photo was asked, or it was deleted after 7 days). It
        // stays for its other patients; with nobody left it is unlinked. Caller saves.
        public static void Release(Context db, PaymentProof p, ICollection<long> childIds)
        {
            var links = db.PaymentProofLinks.Where(l => l.ProofId == p.Id && l.SeparatedAt == null).ToList();
            var childOf = ChildOf(db, links);
            var keep = links.Where(l => childOf.TryGetValue(l.Id, out var c) && !childIds.Contains(c)).OrderBy(l => l.Id).ToList();
            if (keep.Count == 0) { p.UnlinkedAt = DateTime.UtcNow; return; }
            db.PaymentProofLinks.RemoveRange(links.Except(keep));
            if (p.ChildId.HasValue && childIds.Contains(p.ChildId.Value)) p.ChildId = childOf[keep[0].Id];
        }

        // The doctor takes one patient off the transfer (T8). `stays` = a patient who keeps the picture. Caller saves.
        public static void Separate(Context db, PaymentProof p, long childId, long stays)
        {
            var links = db.PaymentProofLinks.Where(l => l.ProofId == p.Id && l.SeparatedAt == null).ToList();
            var childOf = ChildOf(db, links);
            foreach (var l in links) if (childOf.TryGetValue(l.Id, out var c) && c == childId) l.SeparatedAt = DateTime.UtcNow;
            if (p.ChildId == childId) p.ChildId = stays;
        }

        // The doctor already took one of these doses off this picture.
        public static bool WasSeparated(Context db, string proofId, List<long> scheduleIds) =>
            db.PaymentProofLinks.Any(l => l.ProofId == proofId && l.SeparatedAt != null && l.ScheduleId.HasValue && scheduleIds.Contains(l.ScheduleId.Value));

        // Link id -> patient.
        private static Dictionary<long, long> ChildOf(Context db, List<PaymentProofLink> links)
        {
            var ids = links.Where(l => l.ScheduleId.HasValue).Select(l => l.ScheduleId!.Value).ToList();
            var child = db.Schedules.AsNoTracking().Where(s => ids.Contains(s.Id)).Select(s => new { s.Id, s.ChildId }).ToList().ToDictionary(s => s.Id, s => s.ChildId);
            return links.Where(l => l.ScheduleId.HasValue && child.ContainsKey(l.ScheduleId.Value)).ToDictionary(l => l.Id, l => child[l.ScheduleId!.Value]);
        }

        // What the doctor saw in the bank for the whole transfer, shared out: each invoice its own total, a difference on
        // the largest (on the next one when that would go below zero). The sum is always what the doctor typed.
        public static Dictionary<long, decimal> ShareBankAmount(IEnumerable<(long Id, decimal Amount)> invoices, decimal bank)
        {
            var list = invoices.OrderByDescending(i => i.Amount).ThenBy(i => i.Id).ToList();
            var diff = bank - list.Sum(i => i.Amount);
            var map = new Dictionary<long, decimal>();
            foreach (var i in list)
            {
                var share = i.Amount + diff;
                diff = share < 0 ? share : 0;
                map[i.Id] = share < 0 ? 0 : share;
            }
            return map;
        }

        // ---- status of a payment -----------------------------------------------------------------------

        public sealed class Status
        {
            public string ProofStatus = "";      // Screenshot | NoScreenshot | Deleted | NewPhotoAsked
            public string? ProofId;
            public string? NewPhotoNote;
            public string? SamePictureAs;        // "<patient>, <dd MMM>" when the same picture is on another child's payment
            public bool Mixed;                   // a visit with both Cash and Online doses
            public Transfer? Transfer;           // everything this picture covers; null without a picture
            public int Compare;                  // other pictures to look at beside this one
        }

        // Current proof per schedule id / direct sale id (latest, still linked).
        public static Dictionary<long, PaymentProof> CurrentBy(Context db, List<long> ids, bool sales)
        {
            var links = sales
                ? db.PaymentProofLinks.AsNoTracking().Where(l => l.DirectSaleId.HasValue && ids.Contains(l.DirectSaleId.Value)).ToList()
                : db.PaymentProofLinks.AsNoTracking().Where(l => l.ScheduleId.HasValue && l.SeparatedAt == null && ids.Contains(l.ScheduleId.Value)).ToList();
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

        // The same fingerprint on another child's payment (same doctor). Same child, same day = no warning, and patients of
        // the same transfer share one picture row, so they never warn about each other.
        // bySha: every picture of the doctor, when many are asked at once.
        public static string? SameAs(Context db, PaymentProof p, ILookup<string, PaymentProof>? bySha = null)
        {
            var other = (bySha != null ? bySha[p.Sha256] : db.PaymentProofs.AsNoTracking().Where(o => o.DoctorId == p.DoctorId && o.Sha256 == p.Sha256).ToList())
                .Where(o => o.Id != p.Id).OrderBy(o => o.CreatedAt)
                .FirstOrDefault(o => o.ChildId != p.ChildId || Pkt.DayKey(o.CreatedAt) != Pkt.DayKey(p.CreatedAt));
            if (other == null) return null;
            string who = other.ChildId.HasValue
                ? (db.Childs.AsNoTracking().Where(c => c.Id == other.ChildId.Value).Select(c => c.Name).FirstOrDefault() ?? "another patient")
                : "a direct sale";
            return who + ", " + Pkt.Format(other.CreatedAt, "dd MMM");
        }

        // Every transfer of the doctor (visits and direct sales), and which one each invoice and each sale bill is on.
        private sealed class Board
        {
            public Dictionary<string, Transfer> All = new Dictionary<string, Transfer>();
            public Dictionary<long, PaymentProof?> Invoices = new Dictionary<long, PaymentProof?>();
            public Dictionary<string, PaymentProof?> Sales = new Dictionary<string, PaymentProof?>();
            public Dictionary<long, InvoiceInfo> InvoiceInfo = new Dictionary<long, InvoiceInfo>();
        }

        private static Board? BoardFor(Context db, long doctorId)
        {
            var start = StartDay(db, doctorId);
            if (!start.HasValue) return null;
            var b = new Board();
            PaymentProof? Latest(IEnumerable<PaymentProof?> ps) => ps.Where(x => x != null).OrderByDescending(x => x!.CreatedAt).FirstOrDefault();

            var doses = OnlineDoses(db, doctorId, start.Value).AsNoTracking().ToList();
            var byDose = CurrentBy(db, doses.Select(s => s.Id).ToList(), false);
            b.InvoiceInfo = InvoicesOf(db, doses);
            b.All = VisitTransfers(db, doses, byDose, b.InvoiceInfo);
            foreach (var g in doses.Where(s => s.InvoiceSubmissionId.HasValue).GroupBy(s => s.InvoiceSubmissionId!.Value))
                b.Invoices[g.Key] = Latest(g.Select(s => byDose.TryGetValue(s.Id, out var x) ? x : null));

            var rows = OnlineSales(db, doctorId, start.Value).AsNoTracking().ToList();
            var bySale = CurrentBy(db, rows.Select(d => d.Id).ToList(), true);
            foreach (var g in rows.GroupBy(d => d.SaleBillNo ?? ("id-" + d.Id)))
            {
                var p = Latest(g.Select(d => bySale.TryGetValue(d.Id, out var x) ? x : null));
                b.Sales[g.Key] = p;
                if (p == null) continue;
                var done = g.Any(d => d.IsConfirmedByDoctor);
                b.All[p.Id] = new Transfer
                {
                    Proof = p, IsSale = true, AnyConfirmed = done, Days = g.Select(d => d.SaleDate.Date).ToHashSet(),
                    Parts = { new Part { Name = g.First().ClientName ?? "Direct sale", Amount = g.Sum(d => d.TotalSaleValue), Confirmed = done } },
                };
            }
            return b;
        }

        // Status per invoice id and per direct-sale bill for the doctor's reconciliation page.
        public static (Dictionary<long, Status> invoices, Dictionary<string, Status> sales) StatusesForDoctor(Context db, long doctorId)
        {
            var invoices = new Dictionary<long, Status>();
            var sales = new Dictionary<string, Status>();
            var b = BoardFor(db, doctorId);
            if (b == null) return (invoices, sales);

            // Worked out once per picture, not once per invoice.
            var seen = new Dictionary<string, (string? same, int compare)>();
            var bySha = db.PaymentProofs.AsNoTracking().Where(o => o.DoctorId == doctorId).ToList().ToLookup(o => o.Sha256);
            var perPaDay = b.All.Values.Where(t => t.HasPicture).GroupBy(t => t.Proof.PaId).ToDictionary(g => g.Key, g => g.ToList());
            Status Of(PaymentProof? p, bool mixed)
            {
                if (p == null) return new Status { ProofStatus = "NoScreenshot", Mixed = mixed };
                b.All.TryGetValue(p.Id, out var t);
                if (!seen.TryGetValue(p.Id, out var x))
                    seen[p.Id] = x = (SameAs(db, p, bySha), t != null && perPaDay.TryGetValue(p.PaId, out var others) ? others.Count(o => ToCompare(t, o)) : 0);
                return new Status
                {
                    ProofStatus = p.DeletedAt.HasValue ? "Deleted" : (p.NewPhotoAt.HasValue ? "NewPhotoAsked" : "Screenshot"),
                    ProofId = p.Id, NewPhotoNote = p.NewPhotoAt.HasValue ? p.NewPhotoNote : null,
                    SamePictureAs = x.same, Compare = x.compare, Mixed = mixed, Transfer = t,
                };
            }
            foreach (var i in b.Invoices) invoices[i.Key] = Of(i.Value, b.InvoiceInfo.TryGetValue(i.Key, out var info) && info.Mixed);
            foreach (var d in b.Sales) sales[d.Key] = Of(d.Value, false);
            return (invoices, sales);
        }

        // The other pictures to show beside this one, newest first.
        public static List<Transfer> CompareWith(Context db, long doctorId, string proofId)
        {
            var b = BoardFor(db, doctorId);
            if (b == null || !b.All.TryGetValue(proofId, out var me)) return new List<Transfer>();
            return b.All.Values.Where(t => ToCompare(me, t)).OrderByDescending(t => t.Proof.CreatedAt).ToList();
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
            public int Patients = 1;               // patients on the same picture (T1)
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

            var perProof = byDose.Join(doses, x => x.Key, s => s.Id, (x, s) => new { x.Value.Id, s.ChildId })
                                 .GroupBy(x => x.Id).ToDictionary(x => x.Key, x => x.Select(y => y.ChildId).Distinct().Count());
            var askedRows = new Dictionary<(string, DateTime), Needed>();   // a new photo covers every patient of the transfer: one row
            foreach (var g in doses.GroupBy(s => new { s.ChildId, Day = s.GivenDate!.Value.Date })
                                   .OrderBy(g => g.Any(s => byDose.TryGetValue(s.Id, out var x) && x.ChildId == s.ChildId) ? 0 : 1))
            {
                var p = g.Select(s => byDose.TryGetValue(s.Id, out var x) ? x : null).Where(x => x != null)
                         .OrderByDescending(x => x!.CreatedAt).FirstOrDefault();
                bool isConfirmed = g.Any(s => s.InvoiceSubmissionId.HasValue && confirmed.Contains(s.InvoiceSubmissionId.Value));
                var asked = p != null && p.NewPhotoAt.HasValue ? p : null;
                if (asked != null) p = null;   // the doctor asked for a new photo
                bool show = p == null ? !isConfirmed : p.CreatedAt >= recent;
                if (!show) continue;
                var row = new Needed
                {
                    Kind = "Visit", ChildId = g.Key.ChildId,
                    Name = names.TryGetValue(g.Key.ChildId, out var n) ? n : "",
                    Day = g.Key.Day.ToString("yyyy-MM-dd"),
                    Amount = VisitAmount(g, invTotals),
                    ScheduleIds = g.Select(s => s.Id).ToList(),
                    HasPhoto = p != null, ProofId = p == null ? null : p.Id,
                    Doses = string.Join(", ", g.Select(s => doseNames.TryGetValue(s.DoseId, out var dn) ? dn : "").Where(x => x != "")),
                    NewPhotoAsked = asked != null, NewPhotoNote = asked?.NewPhotoNote,
                    Patients = p != null && perProof.TryGetValue(p.Id, out var n1) ? n1 : 1,
                };
                if (asked != null)
                {
                    if (askedRows.TryGetValue((asked.Id, g.Key.Day), out var first))
                    {
                        first.Amount += row.Amount; first.ScheduleIds.AddRange(row.ScheduleIds); first.Patients++;
                        continue;
                    }
                    askedRows[(asked.Id, g.Key.Day)] = row;
                }
                list.Add(row);
            }
            foreach (var a in askedRows.Values.Where(a => a.Patients > 1)) a.Name += " + " + (a.Patients - 1) + " more";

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

        // Transfers this PA can add another patient to (T1): own picture, amount typed, money left on the receipt, nothing
        // confirmed yet. Newest first, at most 5 per day. The app shows those of the payment's own day.
        public static List<Transfer> OffersForPa(Context db, long doctorId, long paId)
        {
            var start = StartDay(db, doctorId);
            if (!start.HasValue) return new List<Transfer>();
            var since = DateTime.UtcNow.AddDays(-KeepDays);
            var ids = (from l in db.PaymentProofLinks
                       join p in db.PaymentProofs on l.ProofId equals p.Id
                       where p.DoctorId == doctorId && p.PaId == paId && p.CreatedAt >= since && p.UnlinkedAt == null && p.DeletedAt == null
                          && p.NewPhotoAt == null && p.ReceiptAmount != null && l.ScheduleId != null && l.SeparatedAt == null
                       select l.ScheduleId!.Value).Distinct().ToList();
            var doses = OnlineDoses(db, doctorId, start.Value).Where(s => ids.Contains(s.Id)).AsNoTracking().ToList();
            var byDose = CurrentBy(db, doses.Select(s => s.Id).ToList(), false);
            return VisitTransfers(db, doses, byDose, InvoicesOf(db, doses)).Values
                .Where(t => t.HasPicture && t.Proof.PaId == paId && !t.AnyConfirmed && t.Difference > OverLimit)
                .GroupBy(t => t.Days.Min())
                .SelectMany(g => g.OrderByDescending(t => t.Proof.CreatedAt).Take(5))
                .OrderByDescending(t => t.Proof.CreatedAt).ToList();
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
