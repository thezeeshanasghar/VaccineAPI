using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VaccineAPI.ModelDTO;
using VaccineAPI.Models;

namespace VaccineAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
    [Owns(OwnerKind.Doctor, "doctorId")]
    [Owns(OwnerKind.Clinic, "clinicId", "OnlineClinicId")]
    [Owns(OwnerKind.Child, "childId")]
    [Owns(OwnerKind.Pa, "paId")]
    public class PnLController : ControllerBase
    {
        private readonly Context _db;

        // Shown as its own direct-expense category: units written off as wastage/breakage/expiry.
        private const string StockLossCategory = "Stock Loss";

        public PnLController(Context db)
        {
            _db = db;
        }

        // GET /api/pnl?doctorId=X&clinicId=Y&fromDate=...&toDate=...&expenseMode=operational|fullCapital|depreciated
        [HttpGet]
        public async Task<IActionResult> GetPnL(
            [FromQuery] long doctorId,
            [FromQuery] long? clinicId,
            [FromQuery] DateTime fromDate,
            [FromQuery] DateTime toDate,
            [FromQuery] string? expenseMode)
        {
            var mode = (expenseMode ?? "operational").ToLower();
            if (mode != "operational" && mode != "fullcapital" && mode != "depreciated")
                mode = "operational";

            var from = fromDate.Date;
            var to = toDate.Date;
            if (from > to)
                return Ok(new { IsSuccess = false, Message = "Invalid date range" });

            // Always load EVERY clinic of the doctor: the shared-expense split must be computed
            // across all clinics, even when the caller asks for one. The clinicId filter is applied
            // only to what is returned (see `shown` below).
            var clinics = await _db.Clinics
                .Where(c => c.DoctorId == doctorId)
                .Select(c => new { c.Id, c.Name })
                .ToListAsync();

            if (clinics.Count == 0 || (clinicId != null && !clinics.Any(c => c.Id == clinicId)))
                return Ok(new { IsSuccess = false, Message = "No clinics found" });

            var clinicIds = clinics.Select(c => c.Id).ToList();

            // --- Vaccine revenue/cost: doses given in range, attributed to the clinic whose stock
            // was used (StockClinicId) so revenue and VaccineCost land on the same clinic. Falls back
            // to the child's clinic only for rows that never recorded a stock clinic.
            var scheduleRows = await _db.Schedules
                .Where(s => clinicIds.Contains(s.StockClinicId ?? s.Child.ClinicId)
                    && s.IsDone == true
                    && s.GivenDate.HasValue
                    && s.GivenDate.Value.Date >= from
                    && s.GivenDate.Value.Date <= to)
                .Select(s => new
                {
                    ClinicId = s.StockClinicId ?? s.Child.ClinicId,
                    Amount = s.Amount ?? 0,
                    VaccineCost = s.VaccineCost ?? 0
                })
                .ToListAsync();

            // --- Consultation income: InvoiceSubmissions in range, excluding cancelled/reversed ---
            var invoiceRows = await _db.InvoiceSubmissions
                .Where(x => clinicIds.Contains(x.ClinicId ?? 0)
                    && x.InvoiceDate.Date >= from
                    && x.InvoiceDate.Date <= to
                    && x.InvoiceStatus != "Cancelled"
                    && x.InvoiceStatus != "UngiveReversal")
                .Select(x => new { ClinicId = x.ClinicId ?? 0, x.ConsultationFee })
                .ToListAsync();

            // --- Direct sales in range (a reversed sale is hard-deleted, so it drops out) ---
            var directSaleRows = await _db.DirectSales
                .Where(d => clinicIds.Contains(d.ClinicId)
                    && d.SaleDate.Date >= from
                    && d.SaleDate.Date <= to)
                .Select(d => new { d.ClinicId, d.TotalSaleValue, d.TotalCostValue, d.Profit })
                .ToListAsync();

            // --- Stock write-offs (AdjustLoss / Wastage / Expiry) in range, at batch unit cost.
            // A write-off that was later reversed is excluded entirely (it never happened).
            var lossTypes = new[]
            {
                InventoryTransactionType.AdjustLoss,
                InventoryTransactionType.Wastage,
                InventoryTransactionType.Expiry
            };
            var reversedIds = _db.InventoryTransactions
                .Where(t => t.ReversesTransactionId != null)
                .Select(t => t.ReversesTransactionId);
            var lossRows = await _db.InventoryTransactions
                .Where(t => t.DoctorId == doctorId
                    && clinicIds.Contains(t.ClinicId)
                    && lossTypes.Contains(t.SourceType)
                    && t.QuantityDelta < 0
                    && t.EventDate.Date >= from
                    && t.EventDate.Date <= to
                    && !reversedIds.Contains(t.Id))
                .Select(t => new { t.ClinicId, Cost = -t.QuantityDelta * (t.UnitCost ?? 0) })
                .ToListAsync();

            // --- Expenses. Every mode takes rows dated inside the range. Depreciated mode also
            // takes capital items bought BEFORE the range: their useful life may still be running,
            // and ExpenseEffectiveAmount returns 0 for any whose life ended before `from`.
            var expenseRows = await _db.Expenses
                .Where(e => e.DoctorId == doctorId
                    && e.ExpenseDate.Date <= to
                    && (e.ExpenseDate.Date >= from
                        || (mode == "depreciated" && e.ExpenseType == "Capital")))
                .ToListAsync();

            var directExpenseRows = expenseRows
                .Where(e => !e.IsShared && e.ClinicId.HasValue && clinicIds.Contains(e.ClinicId.Value))
                .ToList();
            var sharedExpenseRows = expenseRows.Where(e => e.IsShared).ToList();

            decimal ExpenseEffectiveAmount(Expense e)
            {
                var date = e.ExpenseDate.Date;

                if (e.ExpenseType != "Capital")
                    return (date >= from && date <= to) ? e.Amount : 0m;

                if (mode == "operational")
                    return 0m;

                if (mode == "fullcapital")
                    return (date >= from && date <= to) ? e.Amount : 0m;

                // depreciated: straight-line by day over the asset's life, so the full life sums
                // to exactly e.Amount. Charge only the days of that life that fall inside [from, to].
                var lifeMonths = (e.ExpectedLifeYrs.HasValue && e.ExpectedLifeYrs.Value > 0)
                    ? e.ExpectedLifeYrs.Value * 12m
                    : 12m;
                var lifeDays = (int)Math.Round(lifeMonths * 30.4375m);
                if (lifeDays < 1) lifeDays = 1;
                var lifeEnd = date.AddDays(lifeDays - 1);

                var overlapStart = date > from ? date : from;
                var overlapEnd = lifeEnd < to ? lifeEnd : to;
                if (overlapEnd < overlapStart) return 0m;

                var overlapDays = (overlapEnd - overlapStart).Days + 1;
                return Math.Round(e.Amount / lifeDays * overlapDays, 2);
            }

            // --- Build per-clinic breakdown (all clinics) ---
            var breakdowns = new List<PnLClinicBreakdownDTO>();

            foreach (var clinic in clinics)
            {
                var dto = new PnLClinicBreakdownDTO
                {
                    ClinicId = clinic.Id,
                    ClinicName = clinic.Name
                };

                var clinicSchedules = scheduleRows.Where(s => s.ClinicId == clinic.Id);
                dto.VaccineRevenue = clinicSchedules.Sum(s => s.Amount);
                dto.VaccineCost = clinicSchedules.Sum(s => s.VaccineCost);
                dto.VaccineProfit = dto.VaccineRevenue - dto.VaccineCost;

                dto.ConsultationIncome = invoiceRows.Where(x => x.ClinicId == clinic.Id).Sum(x => x.ConsultationFee);

                var clinicDirectSales = directSaleRows.Where(d => d.ClinicId == clinic.Id);
                dto.DirectSaleRevenue = clinicDirectSales.Sum(d => d.TotalSaleValue);
                dto.DirectSaleCost = clinicDirectSales.Sum(d => d.TotalCostValue);
                dto.DirectSaleProfit = clinicDirectSales.Sum(d => d.Profit);

                dto.TotalIncome = dto.VaccineProfit + dto.ConsultationIncome + dto.DirectSaleProfit;

                var categoryGroups = directExpenseRows
                    .Where(e => e.ClinicId == clinic.Id)
                    .GroupBy(e => e.Category)
                    .Select(g => new PnLCategoryAmountDTO
                    {
                        Category = g.Key,
                        Amount = g.Sum(e => ExpenseEffectiveAmount(e))
                    })
                    .Where(c => c.Amount != 0)
                    .ToList();

                var stockLoss = Math.Round(lossRows.Where(l => l.ClinicId == clinic.Id).Sum(l => l.Cost), 2);
                if (stockLoss != 0)
                    categoryGroups.Add(new PnLCategoryAmountDTO { Category = StockLossCategory, Amount = stockLoss });

                dto.ExpensesByCategory = categoryGroups;
                dto.DirectExpenses = categoryGroups.Sum(c => c.Amount);

                breakdowns.Add(dto);
            }

            // --- Shared expense allocation by income share, among clinics with POSITIVE income only.
            // A loss-making clinic gets 0% (never a negative share, which would credit it and push
            // the others above 100%). If no clinic has positive income, split equally.
            var sharedExpensesTotal = sharedExpenseRows.Sum(e => ExpenseEffectiveAmount(e));
            var positiveIncomeTotal = breakdowns.Where(b => b.TotalIncome > 0).Sum(b => b.TotalIncome);

            foreach (var dto in breakdowns)
            {
                decimal sharePercent;
                if (positiveIncomeTotal > 0)
                    sharePercent = dto.TotalIncome > 0 ? dto.TotalIncome / positiveIncomeTotal : 0m;
                else
                    sharePercent = 1m / breakdowns.Count;

                dto.SharedExpenseSharePercent = Math.Round(sharePercent * 100m, 2);
                dto.SharedExpenseShare = Math.Round(sharedExpensesTotal * sharePercent, 2);
                dto.TotalExpenses = dto.DirectExpenses + dto.SharedExpenseShare;
                dto.NetPnL = dto.TotalIncome - dto.TotalExpenses;
            }

            // --- Apply the clinic filter only now, after the split. ---
            var shown = clinicId == null
                ? breakdowns
                : breakdowns.Where(b => b.ClinicId == clinicId).ToList();

            // Shared expenses carried by the shown clinic(s); category lines scaled to that portion.
            var shownSharedTotal = shown.Sum(b => b.SharedExpenseShare);
            var sharedFactor = sharedExpensesTotal != 0 ? shownSharedTotal / sharedExpensesTotal : 0m;

            var sharedExpensesByCategory = sharedExpenseRows
                .GroupBy(e => e.Category)
                .Select(g => new PnLCategoryAmountDTO
                {
                    Category = g.Key,
                    Amount = Math.Round(g.Sum(e => ExpenseEffectiveAmount(e)) * sharedFactor, 2)
                })
                .Where(c => c.Amount != 0)
                .ToList();

            var consolidated = new PnLTotalsDTO
            {
                TotalVaccineRevenue = shown.Sum(b => b.VaccineRevenue),
                TotalVaccineCost = shown.Sum(b => b.VaccineCost),
                TotalVaccineProfit = shown.Sum(b => b.VaccineProfit),
                TotalConsultationIncome = shown.Sum(b => b.ConsultationIncome),
                TotalDirectSaleRevenue = shown.Sum(b => b.DirectSaleRevenue),
                TotalDirectSaleCost = shown.Sum(b => b.DirectSaleCost),
                TotalDirectSaleProfit = shown.Sum(b => b.DirectSaleProfit),
                TotalIncome = shown.Sum(b => b.TotalIncome),
                TotalDirectExpenses = shown.Sum(b => b.DirectExpenses),
                SharedExpensesTotal = shownSharedTotal,
                SharedExpensesByCategory = sharedExpensesByCategory,
                TotalExpenses = shown.Sum(b => b.TotalExpenses),
                NetPnL = shown.Sum(b => b.NetPnL)
            };

            var response = new PnLResponseDTO
            {
                FromDate = from,
                ToDate = to,
                ExpenseMode = mode,
                Clinics = shown,
                Consolidated = consolidated
            };

            return Ok(new { IsSuccess = true, ResponseData = response });
        }
    }
}
