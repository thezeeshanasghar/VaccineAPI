using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using AutoMapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using VaccineAPI.ModelDTO;
using VaccineAPI.Models;
using VaccineAPI.Services;
using iTextSharp.text;
using iTextSharp.text.pdf;
using System.IO;
using VaccineAPI.helper;

namespace VaccineAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class ScheduleController : ControllerBase
    {
        private readonly Context _db;

        private readonly IWebHostEnvironment _host;

        private readonly IMapper _mapper;

        private readonly InventoryTransactionService _inventory;

        private readonly Microsoft.Extensions.Configuration.IConfiguration _config;

        public ScheduleController(Context context, IMapper mapper, IWebHostEnvironment host, InventoryTransactionService inventory, Microsoft.Extensions.Configuration.IConfiguration config)
        {
            _host = host;
            _db = context;
            _mapper = mapper;
            _inventory = inventory;
            _config = config;
        }

        // Secret used to sign parent magic-link tokens. Comes from
        // appsettings ("LinkLogin:Secret") with an env-var fallback, mirroring
        // how DefaultConnection is resolved in Program.cs.
        private string LinkLoginSecret()
        {
            return _config["LinkLogin:Secret"]
                ?? Environment.GetEnvironmentVariable("LinkLoginSecret")
                ?? "";
        }

        // Same mechanism as PAAssignmentController.VerifyCaller — userId/securityStamp must
        // match a real User row's currently-issued SecurityStamp. Applied here to the
        // money-moving endpoints (confirm-invoice, record-payment-mode, mark-payment-collected)
        // that previously trusted a raw client-supplied doctorId/PaId with no identity check
        // at all (see feedback/project_no_api_auth_middleware).
        private bool VerifyCaller(long? userId, string? securityStamp)
            => CallerGuard.VerifyCaller(_db, userId, securityStamp);

        // Give/ungive permission gate for PA/Manager actors, single + bulk. A Doctor actor
        // (no PaId/ManagerId on the DTO) is never checked here — doctors have no permission
        // flags to check against. For a non-doctor actor this both (a) verifies the caller's
        // identity via VerifyCaller/SecurityStamp — a client-supplied PaId/ManagerId with no
        // matching session proves nothing on its own — and (b) checks the specific
        // PaPermission/ManagerPermission flag for the transition being attempted. Returns null
        // when the action is allowed; returns the exact error Response to hand back otherwise.
        // See feedback/project_no_api_auth_middleware and the 2026-09-28 stock audit — this was
        // the single most severe finding: GiveVaccine/UngiveVaccine/BulkGiveVaccines/
        // BulkUngiveVaccines were written by the settings screen and read nowhere else.
        // "Back-date with brand" gate (HISTORICAL_ENTRY_PA_OWNERSHIP_SPEC.md). PA callers only.
        // With the permission OFF (or no papermissions row): (1) the date of an already-given dose
        // cannot change, for any dose; (2) a dose given with a brand (a new give, or a brand
        // change) must be dated today (PKT). Back-dated OHF stays allowed. Doctor/Manager skip it.
        private Response<ScheduleDTO>? CheckBackdateBrandPermission(
            long? paId, bool giving, bool isDisease, bool originallyGiven, DateTime? storedGivenDate,
            long? previousBrandId, long? newBrandId, DateTime? newGivenDate)
        {
            if (!giving || isDisease || !paId.HasValue || !newGivenDate.HasValue)
                return null;
            var allowed = _db.PaPermissions.AsNoTracking()
                .Where(p => p.PaId == paId.Value).Select(p => p.BackdateWithBrand).FirstOrDefault();
            if (allowed)
                return null;

            var newDay = newGivenDate.Value.Date;
            if (originallyGiven && storedGivenDate.HasValue && storedGivenDate.Value.Date != newDay)
                return new Response<ScheduleDTO>(false,
                    "You cannot change the date of a dose that is already given. Ask the doctor to correct it.", null);

            var hasBrand = newBrandId.HasValue && newBrandId.Value > 0;
            var stockEvent = !originallyGiven || previousBrandId != newBrandId;
            if (hasBrand && stockEvent && newDay != Pkt.Today())
                return new Response<ScheduleDTO>(false,
                    "Back-dating with a brand is not allowed for your account. Ask the doctor to enter this dose.", null);

            return null;
        }

        private Response<ScheduleDTO>? CheckGiveUngivePermission(
            long? paId, long? managerId, long? callerUserId, string? securityStamp,
            bool isGive, bool isBulk, long childId)
        {
            // With a session token, who is acting comes from the token, not from the body, and the
            // child must belong to the caller's own practice. Parents and agents can never give or undo.
            var tok = AuthContext.Current;
            if (tok != null)
            {
                if (tok.Role != "DOCTOR" && tok.Role != "PA" && tok.Role != "MANAGER" && tok.Role != "SUPERADMIN")
                    return new Response<ScheduleDTO>(false, "You do not have access to this.", null);
                if (!CallerGuard.OwnsChild(_db, childId))
                    return new Response<ScheduleDTO>(false, "This patient belongs to another practice.", null);
                paId = tok.PaId;
                managerId = tok.ManagerId;
                callerUserId = tok.UserId;
            }
            else if (AuthContext.Enforcing)
            {
                return new Response<ScheduleDTO>(false, "Session could not be verified. Please sign in again.", null);
            }

            if (!paId.HasValue && !managerId.HasValue)
                return null; // doctor actor — no flags apply

            if (!VerifyCaller(callerUserId, securityStamp))
                return new Response<ScheduleDTO>(false, "Session could not be verified. Please sign in again.", null);

            if (paId.HasValue)
            {
                var user = _db.Users.Find(callerUserId!.Value);
                var pa = _db.PersonalAssistant.Find(paId.Value);
                if (pa == null || user == null || pa.UserId != user.Id)
                    return new Response<ScheduleDTO>(false, "Caller does not match the assigned PA.", null);

                var perm = _db.PaPermissions.FirstOrDefault(p => p.PaId == paId.Value);
                bool allowed = isGive
                    ? (isBulk ? perm?.BulkGiveVaccines : perm?.GiveVaccine) ?? false
                    : (isBulk ? perm?.BulkUngiveVaccines : perm?.UngiveVaccine) ?? false;
                if (!allowed)
                    return new Response<ScheduleDTO>(false,
                        $"You do not have permission to {(isGive ? "give" : "ungive")} vaccines. Ask the doctor to enable this.", null);
            }
            else
            {
                var user = _db.Users.Find(callerUserId!.Value);
                var manager = _db.Manager.Find(managerId!.Value);
                if (manager == null || user == null || manager.UserId != user.Id)
                    return new Response<ScheduleDTO>(false, "Caller does not match the assigned Manager.", null);

                var perm = _db.ManagerPermissions.FirstOrDefault(p => p.ManagerId == managerId.Value);
                if (!((perm?.CanGiveVaccine) ?? false))
                    return new Response<ScheduleDTO>(false,
                        $"You do not have permission to {(isGive ? "give" : "ungive")} vaccines. Ask the doctor to enable this.", null);

                // A Manager must never end up as the responsible party for cash reconciliation on
                // a dose — that always has to land on an assigned PA (GetActivePaIdForChild is the
                // same lookup PaymentCollectorPaId itself resolves through). Without an active
                // assignment there is no PA to attribute the payment to, so block the give/ungive
                // outright rather than let it proceed and leave the payment unassigned.
                if (!GetActivePaIdForChild(childId).HasValue)
                    return new Response<ScheduleDTO>(false,
                        "A PA must be assigned to this patient before a vaccine can be given or undone by a Manager.", null);
            }

            return null;
        }

        [RolesOnly("SUPERADMIN")]
        [HttpGet]
        public async Task<Response<List<ScheduleDTO>>> GetAll()
        {
            var list = await _db.Schedules.OrderBy(x => x.Id).ToListAsync();
            List<ScheduleDTO> listDTO = _mapper.Map<List<ScheduleDTO>>(list);

            return new Response<List<ScheduleDTO>>(true, null, listDTO);
        }

        [Owns(OwnerKind.Schedule, "Id")]
        [HttpGet("{id}")]
        public Response<ScheduleDTO> GetSingle(int Id)
        {
            var dbSchedule = _db.Schedules
                .Include(x => x.Dose)
                .ThenInclude(x => x.Vaccine)
                .Include(x => x.Brand)
                .Include(x => x.Child)
                .Where(c => c.Id == Id)
                .FirstOrDefault();
            ScheduleDTO scheduleDTOs = _mapper.Map<ScheduleDTO>(dbSchedule);
            var vaccineId = dbSchedule?.Dose?.VaccineId;
            var dbBrands = _db.VaccineBrands
                .Where(vb => vb.VaccineId == vaccineId)
                .Join(_db.Brands, vb => vb.BrandId, b => b.Id, (vb, b) => b)
                .Distinct()
                .OrderBy(x => x.Name)
                .ToList();
            List<BrandDTO> brandDTOs = _mapper.Map<List<BrandDTO>>(dbBrands);
            scheduleDTOs.Brands = brandDTOs;

            if (dbSchedule != null)
            {
                scheduleDTOs.Manufacturer = dbSchedule.Brand?.Manufacturer ?? "";
                var childClinicId = dbSchedule.Child != null ? dbSchedule.Child.ClinicId : 0;
                var doctorId = _db.Clinics
                    .Where(c => c.Id == childClinicId)
                    .Select(c => c.DoctorId)
                    .FirstOrDefault();
                var clinicId = ResolveClinicIdForStock(doctorId, childClinicId);
                var stock = IsInventoryEnabledForClinic(clinicId)
                    ? GetLatestStockByBrandAndClinic(dbSchedule.BrandId, clinicId)
                    : null;
                scheduleDTOs.Lot = stock?.BatchLot ?? "";
                scheduleDTOs.Expiry = stock?.Expiry;
            }

            return new Response<ScheduleDTO>(true, null, scheduleDTOs);
        }

        // A child never holds two live rows for the same dose. Repeating doses (Flu/Typhoid/Vitamin A)
        // keep exactly one undone row per vaccine; every other dose may exist once (done or not, not
        // skipped). A retry after a failed/partial request therefore finds the row it already created
        // instead of stacking another one.
        private Schedule? FindExistingScheduleForAdd(long childId, Dose? dose, long doseId)
        {
            if (IsInfiniteDose(dose))
                return _db.Schedules
                    .Where(x => x.ChildId == childId && x.Dose.VaccineId == dose!.VaccineId
                        && x.IsDone == false && x.IsSkip != true)
                    .OrderBy(x => x.Date).FirstOrDefault();
            return _db.Schedules
                .Where(x => x.ChildId == childId && x.DoseId == doseId && x.IsSkip != true)
                .OrderBy(x => x.Id).FirstOrDefault();
        }

        [Owns(OwnerKind.Child, "ChildId")]
        [HttpPost("add-schedule")]
        public Response<ScheduleDTO> Insert([FromBody] ScheduleDTO scheduleDTO)
        {
            // PA permission check
            if (scheduleDTO.PaId.HasValue)
            {
                var paPerm = _db.PaPermissions.FirstOrDefault(p => p.PaId == scheduleDTO.PaId.Value);
                if (paPerm == null || !paPerm.AddVaccineToPatientRecord)
                    return new Response<ScheduleDTO>(false, "You do not have permission to add vaccines to the schedule.", null);
            }

            // Check if DoseId is 131 and child is 5 years or older
            if (scheduleDTO.DoseId == 131)
            {
                var child = _db.Childs.FirstOrDefault(x => x.Id == scheduleDTO.ChildId);
                var dose = _db.Doses
                    .Include(x => x.Vaccine)
                    .FirstOrDefault(x => x.Id == scheduleDTO.DoseId);
                var doseName = dose?.Name
                    ?? dose?.Vaccine?.Name
                    ?? $"Dose {scheduleDTO.DoseId}";

                if (child != null)
                {
                    var childAgeInDays = (Pkt.NowWall().Date - child.DOB.Date).TotalDays;
                    var childAgeInYears = childAgeInDays / 365.25;

                    if (childAgeInYears >= 5)
                    {
                        return new Response<ScheduleDTO>(
                            false,
                            $"Cannot add {doseName} for children 5 years or older.",
                            null
                        );
                    }
                }
            }

            // Repeating doses (Flu/Typhoid/Vitamin A) keep exactly one undone row per child+vaccine.
            // The client spawns the next one after every give, so a double tap, retry or a
            // reversal that left an orphan would otherwise stack a second future row.
            var addDose = _db.Doses.Include(x => x.Vaccine).FirstOrDefault(x => x.Id == scheduleDTO.DoseId);
            var existingRow = FindExistingScheduleForAdd(scheduleDTO.ChildId, addDose, scheduleDTO.DoseId);
            if (existingRow != null)
                return new Response<ScheduleDTO>(true, null, _mapper.Map<ScheduleDTO>(existingRow));

            Schedule scheduleDb = _mapper.Map<Schedule>(scheduleDTO);
            scheduleDb.BrandId = null;
            _db.Schedules.Add(scheduleDb);

            if (scheduleDTO.PaId.HasValue)
            {
                var addedDose = _db.Doses.Include(x => x.Vaccine).FirstOrDefault(x => x.Id == scheduleDTO.DoseId);
                var addedDoseName = addedDose?.Name ?? addedDose?.Vaccine?.Name ?? $"Dose {scheduleDTO.DoseId}";
                _db.PaActivityLogs.Add(new PaActivityLog
                {
                    PaId = scheduleDTO.PaId.Value,
                    DoctorId = VaccineAPI.Services.PaDoctor.Resolve(_db, scheduleDTO.PaId, scheduleDTO.ManagerId, scheduleDTO.DoctorId),
                    ClinicId = null,
                    PatientId = scheduleDTO.ChildId,
                    ActionCode = "SCHEDULE_ADD_VACCINE",
                    Description = $"Added {addedDoseName} to schedule for patient {scheduleDTO.ChildId}",
                    Notes = "",
                    IsReversal = false,
                    ActionDate = DateTime.UtcNow
                });
            }

            _db.SaveChanges();
            return new Response<ScheduleDTO>(true, null, scheduleDTO);
        }

        // Every stock effect of a give / ungive / brand-change and the dose record itself are one
        // database transaction: any rejection after stock was touched rolls EVERYTHING back, so a
        // refused request can never leave stock consumed (and a retry can never double-consume).
        // Set by a refused PA/manager ungive (S0/S4); saved after the rollback so the refusal leaves a trace.
        private PaActivityLog? _blockedUngive;

        private Response<ScheduleDTO> InOneTransaction(Func<Response<ScheduleDTO>> work, ScheduleDTO? attempt = null)
        {
            using var tx = _db.Database.BeginTransaction();
            try
            {
                var result = work();
                if (result != null && result.IsSuccess) tx.Commit();
                else { tx.Rollback(); RecordRejected(attempt, result?.Message); VisitReversal.SaveBlockedUngive(_db, _blockedUngive); _blockedUngive = null; }
                return result!;
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }

        // PA_REVERSAL_SPEC.md R11: a refused attempt is an event too. The request's own transaction is rolled back, so
        // this writes one financialaudit row after it, on its own. Only while identity.stamp is on; never throws.
        private void RecordRejected(ScheduleDTO? dto, string? message)
        {
            try
            {
                if (dto == null || !FeatureFlags.IsOn(_db, FinancialAudit.Flag)) return;
                _db.ChangeTracker.Clear();
                long? childId = dto.ChildId > 0 ? dto.ChildId
                    : _db.Schedules.AsNoTracking().Where(x => x.Id == dto.Id).Select(x => (long?)x.ChildId).FirstOrDefault();
                FinancialAudit.Stamp(_db, "Rejected", doctorId: dto.DoctorId > 0 ? dto.DoctorId : (long?)null, childId: childId,
                    scheduleId: dto.Id > 0 ? dto.Id : (long?)null, claimedPaId: IdentityBinding.ClaimedPaId(dto),
                    detail: new { message, isDone = dto.IsDone, boundPaId = dto.PaId, boundManagerId = dto.ManagerId });
                _db.SaveChanges();
            }
            catch { /* auditing must never change the response */ }
        }

        [Owns(OwnerKind.Child, "ChildId")]
        [Owns(OwnerKind.Schedule, "Id")]
        [HttpPut("child-schedule")]
        public Response<ScheduleDTO> Update(ScheduleDTO scheduleDTO)
            => InOneTransaction(() => { IdentityBinding.Bind(_db, scheduleDTO); return UpdateCore(scheduleDTO); }, scheduleDTO);

        private Response<ScheduleDTO> UpdateCore(ScheduleDTO scheduleDTO)
        {
            if (String.IsNullOrEmpty(scheduleDTO.DiseaseYear)) { scheduleDTO.DiseaseYear = ""; }
            {
                var dbSchedule = _db.Schedules
                    .Include(x => x.Dose)
                    .ThenInclude(x => x.Vaccine)
                    .Include(x => x.Child)
                    .Where(c => c.Id == scheduleDTO.Id)
                    .FirstOrDefault();

                if (dbSchedule == null)
                {
                    return new Response<ScheduleDTO>(false, "Schedule not found", null);
                }

                // Server-side give/ungive permission gate — must run before any other logic
                // touches inventory or IsDone. Only fires for a PA/Manager actor (a Doctor has
                // no permission flags to check). scheduleDTO.IsDone==true covers both a fresh
                // give (false->true) and an edit of an already-given dose (true->true, which can
                // still change the recorded brand/date) — both require GiveVaccine/CanGiveVaccine.
                if (scheduleDTO.IsDone != dbSchedule.IsDone || scheduleDTO.IsDone == true)
                {
                    var permError = CheckGiveUngivePermission(
                        scheduleDTO.PaId, scheduleDTO.ManagerId,
                        scheduleDTO.CallerUserId, scheduleDTO.SecurityStamp,
                        isGive: scheduleDTO.IsDone == true, isBulk: false, childId: dbSchedule.ChildId);
                    if (permError != null)
                        return permError;
                }
                // S0: a PA or manager can never ungive a dose on an invoice the doctor already confirmed (no flag).
                // S4 / R5 (pa.ungive.block or reversal.v2): nor any dose that has an invoice link or a payment.
                if (scheduleDTO.IsDone == false && dbSchedule.IsDone && VisitReversal.IsPaOrManager(scheduleDTO.PaId, scheduleDTO.ManagerId))
                {
                    if (VisitReversal.StaffUngiveOnConfirmedInvoice(_db, dbSchedule))
                    {
                        _blockedUngive = VisitReversal.BlockedUngiveLog(_db, scheduleDTO.PaId, scheduleDTO.ManagerId, scheduleDTO.DoctorId, dbSchedule, "invoice already confirmed by the doctor");
                        return new Response<ScheduleDTO>(false, VisitReversal.StaffUngiveConfirmedMsg, null);
                    }
                    if (VisitReversal.PaUngiveBlocked(_db, dbSchedule))
                    {
                        _blockedUngive = VisitReversal.BlockedUngiveLog(_db, scheduleDTO.PaId, scheduleDTO.ManagerId, scheduleDTO.DoctorId, dbSchedule, "invoice or payment exists");
                        return new Response<ScheduleDTO>(false, VisitReversal.PaUngiveAfterPaymentMsg, null);
                    }
                }

                // A doctor ungive deletes the linked invoice; refuse when that invoice is already confirmed.
                if (!scheduleDTO.PaId.HasValue && !scheduleDTO.ManagerId.HasValue && scheduleDTO.IsDone == false
                    && UngiveReversalGuard.DoctorUngiveWouldDeleteConfirmedInvoice(_db, dbSchedule))
                    return new Response<ScheduleDTO>(false, UngiveReversalGuard.ConfirmedInvoiceUngiveMsg, null);

                // CDC 4-day grace outcome for this give (set in the MinGap check below, carried
                // onto the success Response so the client can show the informational note).
                bool graceApplied = false;
                string? graceMessage = null;

                // BUG-16 — a give must carry a real GivenDate. A missing/default value
                // (0001-01-01) or a date on/before the child's DOB is invalid and would slip
                // past the age/future guards below. Reject it before any other give-time check.
                // Disease entries (Chicken Pox / Hepatitis A "had the disease, not the vaccine")
                // are the one exception — there is no given date to record, only the
                // DiseaseYear the frontend collects instead. See the matching IsDisease bypass
                // on the future-date guard below.
                if (scheduleDTO.IsDone == true && scheduleDTO.IsDisease != true)
                {
                    if (!scheduleDTO.GivenDate.HasValue || scheduleDTO.GivenDate.Value.Date <= dbSchedule.Child.DOB.Date)
                        return new Response<ScheduleDTO>(false,
                            "The given date is invalid — it must be after the child's date of birth.", null);
                }

                if (scheduleDTO.IsDone == true && scheduleDTO.IsDisease != true && scheduleDTO.BrandId.HasValue)
                {
                    var brand = _db.Brands.FirstOrDefault(b => b.Id == scheduleDTO.BrandId.Value);
                    if (brand != null && brand.MinAge.HasValue)
                    {
                        var givenDate = scheduleDTO.GivenDate!.Value.Date;
                        var minAllowedDate = calculateDate(dbSchedule.Child.DOB, brand.MinAge.Value).Date;
                        if (givenDate < minAllowedDate)
                            return new Response<ScheduleDTO>(false,
                                brand.Name + " cannot be given before " + minAllowedDate.ToString("dd-MM-yyyy") + ".", null);
                    }
                }

                // Step 2 — Dose.MinAge check at give-time. Skipped for disease entries — there's
                // no given date to check an age floor against (see the BUG-16 bypass above).
                if (scheduleDTO.IsDone == true && scheduleDTO.IsDisease != true && !scheduleDTO.IgnoreMinAgeAtGiveTime)
                {
                    var dose = dbSchedule.Dose;
                    if (dose != null && dose.MinAge > 0)
                    {
                        var minAgeDate = calculateDate(dbSchedule.Child.DOB, dose.MinAge).Date;
                        if (scheduleDTO.GivenDate!.Value.Date < minAgeDate)
                        {
                            var doseName = dose.Name ?? "This dose";
                            if (scheduleDTO.PaId.HasValue)
                                return new Response<ScheduleDTO>(false,
                                    doseName + " cannot be given before " + minAgeDate.ToString("dd-MM-yyyy") + " (minimum age not reached).", null);
                            else
                                return Response<ScheduleDTO>.Warning(
                                    doseName + " minimum age is not reached — earliest allowed date is " + minAgeDate.ToString("dd-MM-yyyy") + ". Override?");
                        }
                    }
                }

                // Step 2b — Dose.MaxAge check at give-time. Same disease exclusion as above.
                if (scheduleDTO.IsDone == true && scheduleDTO.IsDisease != true && !scheduleDTO.IgnoreMaxAgeAtGiveTime)
                {
                    var dose = dbSchedule.Dose;
                    if (dose != null && dose.MaxAge.HasValue)
                    {
                        var maxAgeDate = calculateDate(dbSchedule.Child.DOB, dose.MaxAge.Value).Date;
                        if (scheduleDTO.GivenDate!.Value.Date > maxAgeDate)
                        {
                            var doseName = dose.Name ?? "This dose";
                            if (scheduleDTO.PaId.HasValue)
                                return new Response<ScheduleDTO>(false,
                                    doseName + " cannot be given after " + maxAgeDate.ToString("dd-MM-yyyy") + " (maximum age exceeded).", null);
                            else
                                return Response<ScheduleDTO>.Warning(
                                    doseName + " maximum age is exceeded — latest allowed date was " + maxAgeDate.ToString("dd-MM-yyyy") + ". Override?");
                        }
                    }
                }

                // Step 3 — MinGap check at give-time. Same disease exclusion — a disease record
                // has no given date to measure a gap from, and (being dose 1 of these two
                // vaccines in practice) there's no meaningful previous-dose gap to enforce.
                if (scheduleDTO.IsDone == true && scheduleDTO.IsDisease != true && (dbSchedule.Dose.DoseOrder ?? 0) > 1 && !scheduleDTO.IgnoreMinGapAtGiveTime)
                {
                    var dose = dbSchedule.Dose;
                    if (dose != null && dose.MinGap.HasValue)
                    {
                        var prevDoseForGap = _db.Doses
                            .FirstOrDefault(x => x.VaccineId == dose.VaccineId && x.DoseOrder == (dose.DoseOrder - 1));
                        if (prevDoseForGap != null)
                        {
                            var prevScheduleForGap = _db.Schedules
                                .FirstOrDefault(x => x.ChildId == dbSchedule.ChildId && x.DoseId == prevDoseForGap.Id);
                            var doseName = dose.Name ?? "This dose";

                            bool predecessorGivenSameVaccine = prevScheduleForGap != null
                                && prevScheduleForGap.IsDone
                                && prevScheduleForGap.GivenDate.HasValue;

                            // DTaP combo coverage: this vaccine's predecessor slot may never have
                            // been given directly, but a combo (or another standalone) dose flagged
                            // ContainsDTaP can satisfy it instead. Only applies when this dose's own
                            // vaccine is ContainsDTaP — never loosens the check for any other vaccine.
                            bool predecessorCoveredByDTaP = !predecessorGivenSameVaccine
                                && dose.Vaccine != null && dose.Vaccine.ContainsDTaP
                                && GetDTaPCoverageCount(_db, dbSchedule.ChildId) >= (dose.DoseOrder - 1);

                            // BUG-9 — the previous dose must be recorded as given first (directly, or
                            // via DTaP coverage above). This is a hard block for everyone (no
                            // override): a later dose cannot be given while its predecessor is
                            // unrecorded and uncovered.
                            if (!predecessorGivenSameVaccine && !predecessorCoveredByDTaP)
                            {
                                return new Response<ScheduleDTO>(false,
                                    doseName + " cannot be given until the previous dose of this vaccine is recorded as given.", null);
                            }

                            // Anchor the MinGap floor off the real given date. When the predecessor
                            // was given directly, use its own GivenDate as before; when it was only
                            // satisfied via DTaP coverage, anchor off the most recent DTaP-equivalent
                            // dose actually given (there is no same-vaccine GivenDate to use).
                            DateTime minGapAnchor = predecessorGivenSameVaccine
                                ? prevScheduleForGap!.GivenDate!.Value.Date
                                : GetLastDTaPCoverageGivenDate(_db, dbSchedule.ChildId)!.Value.Date;

                            var minGapDate = calculateDate(minGapAnchor, dose.MinGap.Value).Date;
                            // CDC 4-day grace: unless this vaccine requires exact intervals
                            // (cholera/rabies), a give within 4 days before the floor is valid.
                            var exactInterval = dose.Vaccine != null && dose.Vaccine.ExactIntervalRequired;
                            var enforcedGapDate = exactInterval ? minGapDate : minGapDate.AddDays(-CdcGraceDays);
                            if (scheduleDTO.GivenDate!.Value.Date < enforcedGapDate)
                            {
                                if (scheduleDTO.PaId.HasValue)
                                    return new Response<ScheduleDTO>(false,
                                        doseName + " cannot be given before " + minGapDate.ToString("dd-MM-yyyy") + " (minimum gap from previous dose not met).", null);
                                else
                                    return Response<ScheduleDTO>.Warning(
                                        doseName + " minimum gap is not met — earliest allowed date is " + minGapDate.ToString("dd-MM-yyyy") + ". Override?");
                            }
                            // Accepted, but inside the grace window (1–4 days early) → flag it so
                            // the client shows the CDC note. Not set for exact-interval vaccines.
                            else if (!exactInterval && scheduleDTO.GivenDate!.Value.Date < minGapDate)
                            {
                                graceApplied = true;
                                graceMessage = doseName + " was given " + (minGapDate - scheduleDTO.GivenDate!.Value.Date).Days
                                    + " day(s) before the " + minGapDate.ToString("dd-MM-yyyy")
                                    + " minimum interval — accepted as valid under the CDC 4-day grace period.";
                            }
                        }
                    }
                }

                var previousBrandId = dbSchedule.BrandId;
                // Capture prior IsDone before any mutation — this is the reliable signal for
                // whether inventory was actually deducted for this schedule, since BrandId can
                // be persisted on a not-yet-given schedule by earlier partial saves.
                var wasGiven = dbSchedule.IsDone;
                // PA without "Back-date with brand": brand give must be dated today, and the date of
                // an already-given dose cannot change. Evaluated here, before the brand-correction
                // block below flips wasGiven, against the STORED GivenDate.
                var backdateBrandError = CheckBackdateBrandPermission(
                    scheduleDTO.PaId, scheduleDTO.IsDone == true, scheduleDTO.IsDisease == true,
                    wasGiven == true, dbSchedule.GivenDate, previousBrandId, scheduleDTO.BrandId, scheduleDTO.GivenDate);
                if (backdateBrandError != null) return backdateBrandError;
                // v2: the exact Stock batch the give consumed (from AdministerSync). Drives
                // Schedule.StockId and the certificate lot/expiry. null = OHF / non-consuming /
                // give-at-zero → lot/expiry stay blank (no fabricated fallback, §6.3).
                int? giveConsumedStockId = null;
                bool giveConsumedStockThisRequest = false;   // a stock-consuming give ran in THIS request
                var onlineClinicId = ResolveClinicIdForStock(
                    scheduleDTO.DoctorId,
                    dbSchedule.Child?.ClinicId ?? 0,
                    scheduleDTO.PaId
                );

                if (onlineClinicId <= 0)
                {
                    return new Response<ScheduleDTO>(
                        false,
                        "Unable to resolve online clinic for inventory consumption.",
                        null
                    );
                }

                var inventoryEnabled = IsInventoryEnabledForActor(scheduleDTO.DoctorId, onlineClinicId);
                var inventoryDoctorId = 0L;
                BrandAmount dbBrandInventory = null;

                var dbSchedule2 = _db.Schedules
                  .Include(x => x.Dose)
                      .ThenInclude(x => x.Vaccine)
                  .Include(x => x.Child)
                      .ThenInclude(x => x.Clinic)
                  .Where(c => c.Id == scheduleDTO.Id)
                  .FirstOrDefault();
                if (dbSchedule2 == null)
                {
                    return new Response<ScheduleDTO>(false, "Schedule not found", null);
                }
                BrandAmount dbBrandInventory2 = null;
                var rollbackClinicId = onlineClinicId;

                if (inventoryEnabled)
                {
                    inventoryDoctorId = _db.Clinics
                        .Where(c => c.Id == onlineClinicId)
                        .Select(c => c.DoctorId)
                        .FirstOrDefault();

                    if (inventoryDoctorId <= 0)
                    {
                        return new Response<ScheduleDTO>(
                            false,
                            $"Unable to resolve inventory owner doctor for clinic {onlineClinicId}.",
                            null
                        );
                    }

                    dbBrandInventory = _db.BrandAmounts
                        .Where(
                            b =>
                                b.BrandId == scheduleDTO.BrandId
                                && b.DoctorId == inventoryDoctorId
                                && b.ClinicId == onlineClinicId
                        )
                        .FirstOrDefault();

                }

                // Step 6: the given date being undone, captured before the ungive branch below clears
                // GivenDate, so the cascade can reverse exactly the due-date push that give caused.
                DateTime? ungivenFromDate = (scheduleDTO.IsDone == false && dbSchedule.IsDone == true)
                    ? dbSchedule.GivenDate : null;

                if (scheduleDTO.IsDone == false)
                {
                    // Step 6: a dose can't be ungiven while a LATER dose of the same vaccine is still
                    // given — that would leave the chain out of order. Undo the later dose first.
                    if (dbSchedule.IsDone == true)
                    {
                        var laterGiven = FindLaterGivenDose(dbSchedule, null);
                        if (laterGiven != null)
                            return new Response<ScheduleDTO>(false, LaterDoseGivenMessage(laterGiven), null);
                    }

                    // v2 §6.5a: ungiving a PRE-RESET historical dose (given before the clinic's
                    // StockPeriodStart) is doctor-only and never returns stock. A PA is blocked
                    // outright; the doctor is allowed (the frontend shows the "history only" warning
                    // and only reaches here on confirm). Restore is 0 either way — the give's
                    // ledger row is consumesStock=false (PRE_PERIOD), so UnadministerSync mirrors it.
                    // Manager shares PA's strictness for undo/counters (capped like PA, not
                    // uncapped like Doctor) — Manager is new to clinical actions, same guardrail.
                    bool isNonDoctorActor = scheduleDTO.PaId.HasValue || scheduleDTO.ManagerId.HasValue;

                    if (dbSchedule.IsDone == true && IsPreResetDose(dbSchedule))
                    {
                        // PA/Manager: blocked outright.
                        if (isNonDoctorActor)
                            return new Response<ScheduleDTO>(false,
                                "This is a historical dose from before the current stock period. Ask the doctor to undo it.", null);

                        // Doctor: warn once (no stock is returned; this removes a real vaccination
                        // from the child's history). Client re-submits with ConfirmPreResetUngive=true.
                        if (!scheduleDTO.ConfirmPreResetUngive)
                            return Response<ScheduleDTO>.Warning(
                                "This dose was given before the current stock period. Undoing it returns no stock and removes a real vaccination from this child's history. Undo anyway?");
                    }

                    // PA/Manager: own actions today only
                    if (isNonDoctorActor)
                    {
                        var today = Pkt.NowWall().Date;

                        if (dbSchedule.IsDone == true)
                        {
                            bool ownsGive = scheduleDTO.PaId.HasValue
                                ? dbSchedule.GivenByPaId == scheduleDTO.PaId
                                : dbSchedule.GivenByManagerId == scheduleDTO.ManagerId;
                            if (!ownsGive)
                                return new Response<ScheduleDTO>(false, "You can only undo your own actions.", null);
                            if (!dbSchedule.DoneAt.HasValue || dbSchedule.DoneAt.Value.AddHours(Pkt.OffsetHours).Date != today)
                                return new Response<ScheduleDTO>(false, "You can only undo actions performed today.", null);
                        }

                        if (dbSchedule.IsSkip == true && scheduleDTO.IsSkip == false)
                        {
                            if (dbSchedule.SkippedByPaId != scheduleDTO.PaId)
                                return new Response<ScheduleDTO>(false, "You can only undo your own actions.", null);
                            if (!dbSchedule.SkippedAt.HasValue || dbSchedule.SkippedAt.Value.AddHours(Pkt.OffsetHours).Date != today)
                                return new Response<ScheduleDTO>(false, "You can only undo actions performed today.", null);
                        }
                    }

                    // PA/Manager ungive counter: max 2 per dose
                    if (isNonDoctorActor && dbSchedule.IsDone == true)
                    {
                        if (dbSchedule.UngiveCount >= 2)
                            return new Response<ScheduleDTO>(false, "This vaccine has already been ungiven twice. Contact the doctor.", null);
                        dbSchedule.UngiveCount++;
                    }

                    // PA/Manager unskip counter: max 2 per dose
                    if (isNonDoctorActor && scheduleDTO.IsSkip == false && dbSchedule.IsSkip == true)
                    {
                        if (dbSchedule.UnskipCount >= 2)
                            return new Response<ScheduleDTO>(false, "This vaccine has already been unskipped twice. Contact the doctor.", null);
                        dbSchedule.UnskipCount++;
                    }

                    // PA/Manager skip counter: max 2 per dose (when ungive also sets IsSkip=true)
                    if (isNonDoctorActor && scheduleDTO.IsSkip == true && dbSchedule.IsSkip != true)
                    {
                        if (dbSchedule.SkipCount >= 2)
                            return new Response<ScheduleDTO>(false, "This vaccine has already been skipped twice. Contact the doctor.", null);
                        dbSchedule.SkipCount++;
                    }

                    if (inventoryEnabled && wasGiven && previousBrandId.HasValue)
                    {
                        rollbackClinicId = ResolveClinicIdForUngive(dbSchedule, scheduleDTO.DoctorId, onlineClinicId, scheduleDTO.PaId);
                        var rollbackDoctorId = _db.Clinics
                            .Where(c => c.Id == rollbackClinicId)
                            .Select(c => c.DoctorId)
                            .FirstOrDefault();

                        if (rollbackDoctorId <= 0)
                        {
                            return new Response<ScheduleDTO>(
                                false,
                                $"Unable to resolve inventory owner doctor for rollback clinic {rollbackClinicId}.",
                                null
                            );
                        }

                        dbBrandInventory2 = _db.BrandAmounts
                            .Where(
                                b =>
                                    b.BrandId == previousBrandId
                                    && b.DoctorId == rollbackDoctorId
                                    && b.ClinicId == rollbackClinicId
                            )
                            .FirstOrDefault();
                    }

                    if (inventoryEnabled && wasGiven && previousBrandId.HasValue && dbBrandInventory2 == null)
                    {
                        return new Response<ScheduleDTO>(
                            false,
                            BuildInventoryContextMessage(
                                "Inventory row not found for previous brand",
                                previousBrandId,
                                rollbackClinicId
                            ),
                            null
                        );
                    }

                    // The dose/stock reversal below happens instantly regardless of actor — that
                    // part was never gated and still isn't. What differs is the INVOICE side,
                    // split by actor to match this codebase's existing trust model (doctor actions
                    // are instant everywhere — Cancel, Reassign, ungive itself; PA actions that
                    // touch money get a review layer):
                    //
                    //   DOCTOR ungive → invoice deleted immediately, below. No approval needed —
                    //   a doctor approving their own action to themselves would be circular, and
                    //   canOverridePaidUngive() already treats doctor ungive as unconditionally
                    //   trusted.
                    //
                    //   PA ungive → invoice is left untouched here. Instead this logs a pending
                    //   reversal onto the doctor's existing "Pending Reversal Approvals" queue
                    //   (Payment Reconciliation page — PaActivityLogController's
                    //   GetPendingReversals/ApproveReversal/RejectReversal was already built and
                    //   live, just going unused for this exact case before this fix). Approving
                    //   there is what actually reduces/zeroes the invoice (ApproveReversal's
                    //   "UngiveAfterPayment" branch); rejecting leaves the PA still owing the full
                    //   amount. This is the audit trail: every PA give/ungive/invoice-change that
                    //   touches money surfaces here for the doctor to review.
                    if (wasGiven && (dbSchedule.InvoiceSubmissionId.HasValue || dbSchedule.IsPaymentCollected))
                    {
                        if (scheduleDTO.PaId.HasValue)
                        {
                            _db.PaActivityLogs.Add(new PaActivityLog
                            {
                                PaId = scheduleDTO.PaId.Value,
                                DoctorId = VaccineAPI.Services.PaDoctor.Resolve(_db, scheduleDTO.PaId, scheduleDTO.ManagerId, scheduleDTO.DoctorId),
                                ClinicId = null,
                                PatientId = dbSchedule.ChildId,
                                ActionCode = "UngiveAfterPayment",
                                Description = $"{(dbSchedule.Dose?.Name ?? dbSchedule.Dose?.Vaccine?.Name ?? $"Dose {dbSchedule.DoseId}")} ungiven after invoicing for patient {dbSchedule.ChildId}",
                                // InvoiceSubmissionId captured here because the ungive below wipes
                                // Schedule.InvoiceSubmissionId/GivenDate — ApproveReversal previously
                                // re-derived the invoice by guessing InvoiceDate == GivenDate, which
                                // silently broke once GivenDate was gone by approval time (always
                                // fell back to "today," almost never the invoice's real date). This
                                // FK, captured while it's still known, is what ApproveReversal now
                                // reads directly instead of re-guessing.
                                Notes = $"Amount pending reversal: {dbSchedule.Amount ?? 0} | ScheduleId: {dbSchedule.Id} | InvoiceSubmissionId: {dbSchedule.InvoiceSubmissionId}",
                                IsReversal = true,
                                ActionDate = DateTime.UtcNow
                            });
                        }
                        else if (dbSchedule.InvoiceSubmissionId.HasValue)
                        {
                            var invoiceToDelete = _db.InvoiceSubmissions
                                .FirstOrDefault(i => i.Id == dbSchedule.InvoiceSubmissionId.Value);
                            if (invoiceToDelete != null)
                            {
                                var amendmentsToDelete = _db.InvoiceAmendments
                                    .Where(am => am.InvoiceSubmissionId == invoiceToDelete.Id);
                                _db.InvoiceAmendments.RemoveRange(amendmentsToDelete);

                                // Clear the assignment's own FK if it pointed at this invoice, so
                                // GetByPA doesn't dereference a row that's about to be removed.
                                foreach (var linkedAssignment in _db.PAAssignments
                                    .Where(a => a.InvoiceSubmissionId == invoiceToDelete.Id).ToList())
                                    linkedAssignment.InvoiceSubmissionId = null;

                                _db.InvoiceSubmissions.Remove(invoiceToDelete);
                            }
                        }
                    }

                    // Void (not delete) the per-dose Invoice PDF/QR row — unlike InvoiceSubmission
                    // this may already be a printed/shared certificate, so its QR should resolve to
                    // "cancelled" rather than 404. Same fields the (unreachable) give-branch code
                    // already used for this at line ~889 — this is the actually-reachable copy.
                    if (wasGiven)
                    {
                        var invoiceToVoid = _db.Invoices
                            .FirstOrDefault(i => i.DoseId == dbSchedule.DoseId
                                              && i.ChildId == dbSchedule.ChildId
                                              && i.DoctorId == scheduleDTO.DoctorId
                                              && i.IsVoided == false);
                        if (invoiceToVoid != null)
                        {
                            invoiceToVoid.IsVoided = true;
                            invoiceToVoid.SupersededBy = "UNGIVEN";
                            _db.Entry(invoiceToVoid).State = EntityState.Modified;
                        }
                    }

                    dbSchedule.IsDone = scheduleDTO.IsDone;
                    dbSchedule.GivenDate = null;
                    dbSchedule.DoneAt = null;
                    dbSchedule.GivenByPaId = null;
                    dbSchedule.GivenByManagerId = null;
                    dbSchedule.PaymentMode = "Cash";
                    dbSchedule.OnlineService = null;
                    dbSchedule.IsPaymentApproved = false;
                    dbSchedule.PaymentCollectorPaId = null;
                    dbSchedule.IsPaymentCollected = false;
                    dbSchedule.BrandId = null;
                    dbSchedule.Amount = null;
                    dbSchedule.VaccineCost = null;
                    dbSchedule.InvoiceSubmissionId = null;
                    dbSchedule.IsSkip = scheduleDTO.IsSkip;
                    if (scheduleDTO.IsSkip == true)
                    {
                        dbSchedule.SkippedByPaId = scheduleDTO.PaId;
                        dbSchedule.SkippedAt = scheduleDTO.PaId.HasValue ? DateTime.UtcNow : (DateTime?)null;
                    }
                    else
                    {
                        dbSchedule.SkippedByPaId = null;
                        dbSchedule.SkippedAt = null;
                    }

                    ScheduleDTO newData2 = _mapper.Map<ScheduleDTO>(dbSchedule);
                    if (inventoryEnabled && dbBrandInventory2 != null)
                    {
                        if (wasGiven && previousBrandId.HasValue)
                        {
                            // scheduleDTO.GivenDate isn't sent on an ungive request — use the
                            // dose's own recorded given date for the ledger event.
                            var ungiveEventDate = scheduleDTO.GivenDate ?? dbSchedule.GivenDate ?? DateTime.UtcNow;
                            _inventory.UnadministerSync(dbBrandInventory2.DoctorId, rollbackClinicId,
                                previousBrandId.Value, dbSchedule.Id, ungiveEventDate, scheduleDTO.PaId);
                        }
                    }
                    else if (!inventoryEnabled && wasGiven && previousBrandId.HasValue && _inventory.HasLiveGive(dbSchedule.Id))
                    {
                        // Inventory was switched off after this dose consumed stock: the recorded
                        // movement must still be reversed (it carries its own batch and clinic).
                        var ungiveEventDate = scheduleDTO.GivenDate ?? dbSchedule.GivenDate ?? DateTime.UtcNow;
                        _inventory.UnadministerSync(scheduleDTO.DoctorId, dbSchedule.Child?.ClinicId ?? 0,
                            previousBrandId.Value, dbSchedule.Id, ungiveEventDate, scheduleDTO.PaId);
                    }
                    // Step 6: take back the due-date push this give caused on the later doses.
                    if (ungivenFromDate.HasValue)
                        UndoDownstreamPushAfterUngive(dbSchedule, ungivenFromDate.Value);
                    // This branch returns before the audit at the bottom of Update(), so log the ungive here.
                    if (wasGiven)
                        AuditGiveOrUngive(new[] { dbSchedule }, false, 0, scheduleDTO);
                    // A doctor ungive that empties the PA's visit ends it like an approved refusal (spec §11).
                    if (wasGiven && AssignmentAudit.Actor(scheduleDTO.PaId, scheduleDTO.ManagerId, scheduleDTO.DoctorId).Type == "DOCTOR")
                        VisitReversal.CloseEmptied(_db, new[] { dbSchedule }, "Ungiven by the doctor");
                    // Runs inside the request-wide transaction opened by Update() — committed or rolled back as one.
                    try
                    {
                        _inventory.SaveAndAssert();
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        return new Response<ScheduleDTO>(false, "Inventory was updated by another action just now. Please retry.", null);
                    }
                    return new Response<ScheduleDTO>(true, "Congratulations", newData2);
                }

                // v2 true→true brand-correction fix: a dose already marked given, submitted again
                // as given but with a DIFFERENT brand (e.g. a PA picked the wrong brand and it's
                // being corrected), used to fall straight through to overwriting BrandId at the
                // bottom of this method with no stock re-evaluation at all — the old brand's
                // deduction was never reversed and the new brand was never deducted. Reverse the
                // old brand here, exactly the way a real ungive would (same UnadministerSync,
                // keyed off this schedule's own last Administer ledger row), then fall into the
                // normal consuming-give block below, which is already scoped to the NEW BrandId.
                if (wasGiven && scheduleDTO.IsDone == true && scheduleDTO.IsDisease != true
                    && previousBrandId != scheduleDTO.BrandId)
                {
                    if (inventoryEnabled && previousBrandId.HasValue)
                    {
                        var brandChangeRollbackClinicId = ResolveClinicIdForUngive(
                            dbSchedule, scheduleDTO.DoctorId, onlineClinicId, scheduleDTO.PaId);
                        var brandChangeRollbackDoctorId = _db.Clinics
                            .Where(c => c.Id == brandChangeRollbackClinicId)
                            .Select(c => c.DoctorId)
                            .FirstOrDefault();

                        if (brandChangeRollbackDoctorId <= 0)
                        {
                            return new Response<ScheduleDTO>(
                                false,
                                $"Unable to resolve inventory owner doctor for rollback clinic {brandChangeRollbackClinicId}.",
                                null
                            );
                        }

                        var previousBrandInventory = _db.BrandAmounts
                            .Where(
                                b =>
                                    b.BrandId == previousBrandId
                                    && b.DoctorId == brandChangeRollbackDoctorId
                                    && b.ClinicId == brandChangeRollbackClinicId
                            )
                            .FirstOrDefault();

                        if (previousBrandInventory == null)
                        {
                            return new Response<ScheduleDTO>(
                                false,
                                BuildInventoryContextMessage(
                                    "Inventory row not found for previous brand",
                                    previousBrandId,
                                    brandChangeRollbackClinicId
                                ),
                                null
                            );
                        }

                        var brandChangeEventDate = dbSchedule.GivenDate ?? scheduleDTO.GivenDate ?? DateTime.UtcNow;
                        _inventory.UnadministerSync(brandChangeRollbackDoctorId, brandChangeRollbackClinicId,
                            previousBrandId.Value, dbSchedule.Id, brandChangeEventDate, scheduleDTO.PaId);

                        // Runs inside the request-wide transaction opened by Update() — committed or rolled back as one.
                        try
                        {
                            _inventory.SaveAndAssert();
                        }
                        catch (DbUpdateConcurrencyException)
                        {
                            return new Response<ScheduleDTO>(false, "Inventory was updated by another action just now. Please retry.", null);
                        }
                    }

                    // Now treat this exactly like a fresh give for the NEW brand — same decision
                    // model, same FEFO deduction, same unbatched-confirmation gate. wasGiven is
                    // deliberately NOT reset (ungive-vs-give branches above already ran); this
                    // local override only widens the gate below so the new brand actually gets
                    // consumed instead of silently skipped.
                    wasGiven = false;
                }

                // Disease entries carry no GivenDate at all (see the BUG-16 bypass above) and
                // never touch a brand/stock, so none of the date/inventory work below applies —
                // skip straight past it to the disease-skip block just after this if.
                if (!wasGiven && scheduleDTO.IsDisease != true)
                {
                    // v2 date policy (§8): a dose can never be marked given with a FUTURE date,
                    // on any path. Reject before any inventory/IsDone work.
                    if (scheduleDTO.GivenDate!.Value.Date > Pkt.Today())
                    {
                        return new Response<ScheduleDTO>(false,
                            "The given date cannot be in the future.", null);
                    }

                    // v2 deduction-decision model (§6.2a). Resolves whether this give consumes
                    // stock and why. For a backdated, in-period, brand give the frontend must have
                    // supplied ReRecordHistorical (the "from our stock / just recording" answer).
                    var stockPeriodStart = _db.Clinics
                        .Where(c => c.Id == onlineClinicId).Select(c => c.StockPeriodStart).FirstOrDefault();
                    var decision = InventoryTransactionService.ResolveGiveDecision(
                        scheduleDTO.BrandId, scheduleDTO.GivenDate.Value, stockPeriodStart, scheduleDTO.ReRecordHistorical);

                    if (decision.NeedsPrompt)
                    {
                        // Backdated in-period brand give with no answer — the client should have
                        // prompted. Reject rather than silently deduct or silently skip.
                        return new Response<ScheduleDTO>(false,
                            "This dose is backdated. Choose whether it came from your stock before saving.", null);
                    }

                    // Null brand means OHF/external source; do not consume inventory.
                    if (inventoryEnabled && scheduleDTO.BrandId.HasValue && scheduleDTO.BrandId.Value > 0)
                    {
                        if (dbBrandInventory == null)
                        {
                            return new Response<ScheduleDTO>(
                                false,
                                BuildInventoryContextMessage(
                                    "Inventory row not found for brand",
                                    scheduleDTO.BrandId,
                                    onlineClinicId
                                ),
                                null
                            );
                        }

                        // v2: unbatched-give confirmation. Only relevant when this give would
                        // actually consume stock — gated on decision.ConsumesStock so a
                        // pre-period/OHF/historical give (which never needed a batch) is never
                        // asked about a missing one. Belt-and-suspenders: reject rather than
                        // silently record unbatched if the client hasn't answered yet.
                        if (decision.ConsumesStock
                            && !_inventory.HasFillableBatch(scheduleDTO.BrandId.Value, onlineClinicId, scheduleDTO.GivenDate)
                            && scheduleDTO.ConfirmUnbatchedGive == null)
                        {
                            return new Response<ScheduleDTO>(false,
                                "No stock batch found for this vaccine. Choose whether to record it as unbatched.", null);
                        }

                        // v2: a give never hard-blocks on zero stock — a physically-given dose is
                        // always recordable (§2.8 exception). AdministerSync handles the give-at-zero
                        // case (records, floors Count at 0, flags NeedsReconcile). The old
                        // Count<=0 rejection is removed for the consuming path.
                        // The picked batch must be the deducted batch — refuse rather than swap.
                        var pickedBatchProblem = decision.ConsumesStock
                            ? _inventory.PickedBatchProblem(scheduleDTO.BrandId.Value, onlineClinicId,
                                scheduleDTO.Lot, scheduleDTO.Expiry, scheduleDTO.GivenDate.Value)
                            : null;
                        if (pickedBatchProblem != null)
                            return new Response<ScheduleDTO>(false, pickedBatchProblem, null);

                        _inventory.AdministerSync(dbBrandInventory, onlineClinicId, dbSchedule.Id,
                            scheduleDTO.GivenDate.Value, scheduleDTO.PaId,
                            decision.ConsumesStock, decision.Reason, out giveConsumedStockId,
                            scheduleDTO.Lot, scheduleDTO.Expiry);
                        giveConsumedStockThisRequest = decision.ConsumesStock;

                        // Persist the inventory deduction in its own transaction, right here,
                        // rather than deferring to whichever SaveChanges() this method happens to
                        // hit later (there are two further down, on different branches). Same
                        // narrow-transaction pattern used across the stock controllers.
                        // Runs inside the request-wide transaction opened by Update() — committed or rolled back as one.
                        try
                        {
                            _inventory.SaveAndAssert();
                        }
                        catch (DbUpdateConcurrencyException)
                        {
                            return new Response<ScheduleDTO>(false, "Inventory was updated by another action just now. Please retry.", null);
                        }
                    }
                }

                if (scheduleDTO.IsDisease == true)
                {
                    var nextDoses = _db.Doses
                        .Where(x => x.VaccineId == dbSchedule.Dose.VaccineId)
                        .ToList();
                    foreach (var dose in nextDoses)
                    {
                        if (dose.Id != dbSchedule.DoseId)
                        {
                            var childschedule = _db.Schedules
                                .Where(x => x.ChildId == dbSchedule.Child.Id && x.DoseId == dose.Id)
                                .FirstOrDefault();
                            if (childschedule != null)
                                childschedule.IsSkip = true;
                        }
                    }
                }

                // hpv doses skip and add
                if (dbSchedule.Dose.Name.StartsWith("HPV") && dbSchedule.Dose.DoseOrder == 1)
                {
                    var daysDifference = Convert.ToInt32(
                        (scheduleDTO.GivenDate!.Value.Date - dbSchedule.Child.DOB.Date).TotalDays
                    );

                    // Console.WriteLine (daysDifference);
                    if (daysDifference > 5475)
                    {
                        // CHANGE NEXT DOSES
                        var nextDoses = _db.Doses
                            .Where(x => x.VaccineId == dbSchedule.Dose.VaccineId)
                            .ToList();
                        foreach (var dose in nextDoses)
                        {
                            if (dose.DoseOrder == 2)
                            {
                                var childschedule = _db.Schedules
                                    .Where(
                                        x => x.ChildId == dbSchedule.Child.Id && x.DoseId == dose.Id
                                    )
                                    .FirstOrDefault();
                                childschedule.IsSkip = false;
                                childschedule.Date = calculateDate(scheduleDTO.GivenDate!.Value.Date, dose.MinGap ?? 30);
                            }

                            if (dose.DoseOrder == 3)
                            {
                                var childschedule = _db.Schedules
                                    .Where(
                                        x => x.ChildId == dbSchedule.Child.Id && x.DoseId == dose.Id
                                    )
                                    .FirstOrDefault();
                                childschedule.IsSkip = false;
                                childschedule.Date = calculateDate(scheduleDTO.GivenDate!.Value.Date, 180);
                            }
                        }

                        // SAVE CURRENT DOSE
                        dbSchedule.BrandId = scheduleDTO.BrandId;
                        // Site: nurse-chosen at give-time (not derived from Brand like Route). Validated
                        // against the brand's route — forced-single routes coerce, invalid ones drop.
                        dbSchedule.Site = NormalizeSiteForRoute(BrandRoute(scheduleDTO.BrandId), scheduleDTO.Site);
                        dbSchedule.Weight = scheduleDTO.Weight;
                        dbSchedule.Height = scheduleDTO.Height;
                        dbSchedule.Circle = scheduleDTO.Circle;
                        dbSchedule.IsDone = scheduleDTO.IsDone;
                        dbSchedule.GivenDate = scheduleDTO.GivenDate;
                        dbSchedule.DoneAt = scheduleDTO.IsDone ? DateTime.UtcNow : (DateTime?)null;
                        if (scheduleDTO.PaymentMode != null) dbSchedule.PaymentMode = scheduleDTO.PaymentMode;
                        dbSchedule.OnlineService = scheduleDTO.OnlineService;
                        dbSchedule.IsPaymentApproved = false;
                        dbSchedule.DiseaseYear = scheduleDTO.DiseaseYear;
                        dbSchedule.IsDisease = scheduleDTO.IsDisease;
                        var stockClinicId = ResolveClinicIdForStock(scheduleDTO.DoctorId, dbSchedule.Child?.ClinicId ?? 0, scheduleDTO.PaId);
                        var stockPeriodStartForStamp = _db.Clinics
                            .Where(c => c.Id == onlineClinicId).Select(c => c.StockPeriodStart).FirstOrDefault();
                        var stampDecision = InventoryTransactionService.ResolveGiveDecision(
                            scheduleDTO.BrandId, scheduleDTO.GivenDate.Value, stockPeriodStartForStamp, scheduleDTO.ReRecordHistorical);
                        // v2 lot/expiry stamping:
                        //  - consuming brand give that drew a batch → stamp that exact batch.
                        //  - consuming brand give at ZERO stock (no batch) → blank (no fabrication).
                        //  - non-consuming give (OHF / historical) → keep operator-typed lot if any.
                        bool blankIfNoBatch = stampDecision.ConsumesStock
                            && scheduleDTO.BrandId.HasValue && scheduleDTO.BrandId.Value > 0;
                        dbSchedule.StockId = giveConsumedStockId;
                        ApplyStockSourceFields(dbSchedule, scheduleDTO, stockClinicId,
                            giveConsumedStockId, blankIfNoBatch);
                        dbSchedule.Validity = scheduleDTO.Validity;

                        ScheduleDTO newData1 = _mapper.Map<ScheduleDTO>(dbSchedule);
                        _inventory.SaveAndAssert();
                        return new Response<ScheduleDTO>(true, "congratulations", newData1)
                        { GraceApplied = graceApplied, GraceMessage = graceMessage };
                    }
                }

                // for MENACWY Rules on brand Selection start
                if (dbSchedule.Dose.Name.StartsWith("MenACWY") && dbSchedule.Dose.DoseOrder == 1)
                {
                    var doseBrand = _db.Brands.FirstOrDefault(x => x.Id == scheduleDTO.BrandId);
                    var daysDifference = Convert.ToInt32(
                        (scheduleDTO.GivenDate!.Value.Date - dbSchedule.Child.DOB.Date).TotalDays
                    );

                    if (doseBrand != null)
                    {
                        // Match the trade name case-insensitively so the DB collation flip to
                        // utf8mb4_bin (case-sensitive) can't silently break the dose-2 skip rule
                        // when a brand is stored as "Menactra"/"Nimenrix" rather than upper-case.
                        string brandName = (doseBrand.Name ?? "").Trim();
                        if (daysDifference > 729 && brandName.Equals("MENACTRA", StringComparison.OrdinalIgnoreCase))
                        {
                            var nextDose = _db.Doses.FirstOrDefault(x =>
                                x.VaccineId == dbSchedule.Dose.VaccineId && x.DoseOrder == 2
                            );

                            if (nextDose != null)
                            {
                                var nextSchedule = _db.Schedules.FirstOrDefault(x =>
                                    x.ChildId == dbSchedule.Child.Id && x.DoseId == nextDose.Id
                                );

                                if (nextSchedule != null)
                                {
                                    nextSchedule.IsSkip = true;
                                }
                            }
                        }
                        else if (daysDifference > 364 && brandName.Equals("NIMENRIX", StringComparison.OrdinalIgnoreCase))
                        {
                            var nextDose = _db.Doses.FirstOrDefault(x =>
                                x.VaccineId == dbSchedule.Dose.VaccineId && x.DoseOrder == 2
                            );

                            if (nextDose != null)
                            {
                                var nextSchedule = _db.Schedules.FirstOrDefault(x =>
                                    x.ChildId == dbSchedule.Child.Id && x.DoseId == nextDose.Id
                                );

                                if (nextSchedule != null)
                                {
                                    nextSchedule.IsSkip = true;
                                }
                            }
                        }
                    }
                }

                // for MENACWY Rules on brand Selection end

                // // for flu and typhoid
                //   if (dbSchedule.Dose.Name.StartsWith ("Flu") || dbSchedule.Dose.Name.StartsWith ("Typhoid")) {
                //      var nextDose = _db.Doses.Where (x => x.VaccineId == dbSchedule.Dose.VaccineId && x.DoseOrder == (dbSchedule.Dose.DoseOrder + 1)).ToList ();
                //     if (nextDose != null){
                //         var nextschedule = _db.Schedules.Where(x => x.ChildId == dbSchedule.Child.Id && x.DoseId == nextDose.Id).FirstOrDefault();
                //     }
                //   }
                if (dbSchedule.Dose.DoseOrder != 1 && scheduleDTO.IsSkip != true)
                {
                    var prevdose = _db.Doses
                        .Where(
                            x =>
                                x.VaccineId == dbSchedule.Dose.VaccineId
                                && x.DoseOrder == (dbSchedule.Dose.DoseOrder - 1)
                        )
                        .FirstOrDefault();
                    if (prevdose == null)
                    {
                        return new Response<ScheduleDTO>(false, "previous dose not found", null);
                    }
                    var previousSchedule = _db.Schedules
                        .Where(x => x.ChildId == dbSchedule.ChildId && x.DoseId == prevdose.Id)
                        .FirstOrDefault();
                    if (previousSchedule != null)
                    {
                        if (previousSchedule.IsSkip != true && previousSchedule.IsDone == false)
                            return new Response<ScheduleDTO>(
                                false,
                                "previous dose is not given",
                                null
                            );
                    }
                }

                // PA/Manager give counter: max 2 per dose
                if ((scheduleDTO.PaId.HasValue || scheduleDTO.ManagerId.HasValue) && scheduleDTO.IsDone == true)
                {
                    if (dbSchedule.GiveCount >= 2)
                        return new Response<ScheduleDTO>(false, "This vaccine has already been given twice. Contact the doctor.", null);
                    dbSchedule.GiveCount++;
                }

                // PA skip counter (standalone skip, not from ungive path): max 2 per dose
                if (scheduleDTO.PaId.HasValue && scheduleDTO.IsSkip == true && dbSchedule.IsDone == false && dbSchedule.IsSkip != true)
                {
                    if (dbSchedule.SkipCount >= 2)
                        return new Response<ScheduleDTO>(false, "This vaccine has already been skipped twice. Contact the doctor.", null);
                    dbSchedule.SkipCount++;
                }

                dbSchedule.BrandId = scheduleDTO.BrandId;
                dbSchedule.Weight = scheduleDTO.Weight;
                dbSchedule.Height = scheduleDTO.Height;
                dbSchedule.Circle = scheduleDTO.Circle;

                // Ungive-after-download: create an InvoiceAmendment so it appears on the
                // doctor's Payment Reconciliation page. PA/Manager payable stays unchanged until
                // doctor acts. Doctor APPROVE → payable drops to 0. Doctor REJECT → still owed.
                if (scheduleDTO.IsDone == false && dbSchedule.IsDone == true && (scheduleDTO.PaId.HasValue || scheduleDTO.ManagerId.HasValue))
                {
                    var invoiceDateMin2 = Pkt.Today().AddDays(-1);
                    var invoiceDateMax2 = Pkt.Today().AddDays(1);
                    var invSub = _db.InvoiceSubmissions.FirstOrDefault(x =>
                        x.ChildId == dbSchedule.ChildId &&
                        x.DoctorId == scheduleDTO.DoctorId &&
                        x.InvoiceDate.Date >= invoiceDateMin2 &&
                        x.InvoiceDate.Date <= invoiceDateMax2 &&
                        x.TotalAmount > 0);

                    if (invSub != null && !invSub.HasPendingAmendment)
                    {
                        _db.InvoiceAmendments.Add(new InvoiceAmendment
                        {
                            InvoiceSubmissionId = invSub.Id,
                            AmendmentType = "Ungive",
                            OldAmount = invSub.TotalAmount,
                            NewAmount = 0,
                            PaId = scheduleDTO.PaId,
                            ManagerId = scheduleDTO.ManagerId,
                            DoctorId = VaccineAPI.Services.PaDoctor.Resolve(_db, scheduleDTO.PaId, scheduleDTO.ManagerId, scheduleDTO.DoctorId),
                            Notes = scheduleDTO.ManagerId.HasValue
                                ? $"Manager ungave vaccine after invoice was downloaded. ScheduleId: {dbSchedule.Id}. Payment collected: {dbSchedule.IsPaymentCollected}"
                                : $"PA ungave vaccine after invoice was downloaded. ScheduleId: {dbSchedule.Id}. Payment collected: {dbSchedule.IsPaymentCollected}",
                            CreatedAt = DateTime.UtcNow
                        });
                        invSub.InvoiceStatus = "UngiveReversal";
                        invSub.HasPendingAmendment = true;
                        _db.Entry(invSub).State = EntityState.Modified;
                    }
                }

                // Void the Invoice row immediately on ungive so the QR code on any downloaded PDF
                // shows "INVOICE CANCELLED" rather than the original valid invoice.
                if (scheduleDTO.IsDone == false && dbSchedule.IsDone == true)
                {
                    var invoiceToVoid = _db.Invoices
                        .FirstOrDefault(i => i.DoseId == dbSchedule.DoseId
                                          && i.ChildId == dbSchedule.ChildId
                                          && i.DoctorId == scheduleDTO.DoctorId
                                          && i.IsVoided == false);
                    if (invoiceToVoid != null)
                    {
                        invoiceToVoid.IsVoided = true;
                        invoiceToVoid.SupersededBy = "UNGIVEN";
                        _db.Entry(invoiceToVoid).State = EntityState.Modified;
                    }
                }

                dbSchedule.IsDone = scheduleDTO.IsDone;
                dbSchedule.GivenDate = scheduleDTO.GivenDate;
                dbSchedule.DoneAt = scheduleDTO.IsDone ? DateTime.UtcNow : (DateTime?)null;
                dbSchedule.GivenByPaId = scheduleDTO.IsDone ? scheduleDTO.PaId : null;
                // Manager attribution — separate column, never GivenByPaId (see field comment
                // on Schedule.GivenByManagerId for why: FK-space collision risk in cash math).
                dbSchedule.GivenByManagerId = scheduleDTO.IsDone ? scheduleDTO.ManagerId : null;
                if (scheduleDTO.IsDone && scheduleDTO.PaId.HasValue)
                    dbSchedule.PaymentCollectorPaId = scheduleDTO.PaId;
                else if (scheduleDTO.IsDone)
                    // Manager give falls through here too (ManagerId set, PaId null) — correct,
                    // since Manager never collects payment; the assigned PA still does, resolved
                    // via the child's active assignment same as a Doctor give would be.
                    dbSchedule.PaymentCollectorPaId = GetActivePaIdForChild(dbSchedule.ChildId, dbSchedule.Id);
                else
                    dbSchedule.PaymentCollectorPaId = null;
                if (scheduleDTO.PaymentMode != null) dbSchedule.PaymentMode = scheduleDTO.PaymentMode;
                dbSchedule.OnlineService = scheduleDTO.OnlineService;
                dbSchedule.IsPaymentApproved = false;
                dbSchedule.DiseaseYear = scheduleDTO.DiseaseYear;
                dbSchedule.IsDisease = scheduleDTO.IsDisease;
                var onlineStockClinicId = ResolveClinicIdForStock(scheduleDTO.DoctorId, dbSchedule.Child?.ClinicId ?? 0, scheduleDTO.PaId);
                if (giveConsumedStockThisRequest)
                {
                    // Stamp the batch the give ACTUALLY consumed (or blank for a pending dose) — never a
                    // "latest batch" guess that can differ from what FEFO deducted.
                    dbSchedule.StockId = giveConsumedStockId;
                    ApplyStockSourceFields(dbSchedule, scheduleDTO, onlineStockClinicId, giveConsumedStockId, true);
                }
                else
                {
                    ApplyStockSourceFields(dbSchedule, scheduleDTO, onlineStockClinicId);
                }
                dbSchedule.Validity = scheduleDTO.Validity;
                dbSchedule.IsPAApprove = scheduleDTO.IsPAApprove;
                ChangeDueDatesOfInjectedSchedule(scheduleDTO, dbSchedule);
                ScheduleDTO newData = _mapper.Map<ScheduleDTO>(dbSchedule);
                // Auto-create assignment when PA gives a vaccine with no prior open assignment,
                // and pin this dose to it — covers both "first dose under a brand new
                // assignment" and "extra dose given mid-visit, not in the original pinned set."
                long giveAssignmentId = 0;
                if (scheduleDTO.IsDone && scheduleDTO.PaId.HasValue && scheduleDTO.DoctorId > 0)
                {
                    // Give-side gate (HISTORICAL_ENTRY_PA_OWNERSHIP_SPEC Enforcement A): a dose with no brand,
                    // no invoice, no fee and no payment carries no money, so it creates no assignment, no pin
                    // and no collector stamp. GivenByPaId stays (credit). A dose already pinned by an open
                    // assignment (a planned visit) keeps its owner and is untouched.
                    if (GiveSkipsAssignment(dbSchedule))
                    {
                        dbSchedule.PaymentCollectorPaId = null;
                    }
                    else
                    {
                        var assignmentId = EnsurePAAssignment(dbSchedule.ChildId, scheduleDTO.PaId.Value, scheduleDTO.DoctorId, dbSchedule.Child != null ? (long?)dbSchedule.Child.ClinicId : null, dbSchedule);
                        LinkScheduleToAssignment(assignmentId, dbSchedule.Id);
                        giveAssignmentId = assignmentId;
                    }
                }
                // Re-give while a PA's ungive-after-payment request is still undecided: put the dose back on its invoice.
                if (!wasGiven && dbSchedule.IsDone)
                    UngiveReversalGuard.RelinkOnRegive(_db, dbSchedule);
                if (wasGiven != dbSchedule.IsDone)
                    AuditGiveOrUngive(new[] { dbSchedule }, dbSchedule.IsDone, giveAssignmentId, scheduleDTO);
                _inventory.SaveAndAssert();
                return new Response<ScheduleDTO>(true, "congratulations", newData)
                { GraceApplied = graceApplied, GraceMessage = graceMessage };
            }
        }

        [Owns(OwnerKind.Child, "ChildId")]
        [Owns(OwnerKind.Schedule, "Id")]
        [HttpPatch("after-injection")]
        public Response<ScheduleDTO> AfterInjection(ScheduleDTO scheduleDTO)
        {
            var dbSchedule = _db.Schedules
                .Include(x => x.Dose)
                .Include(x => x.Child)
                .Where(x => x.Id == scheduleDTO.Id)
                .FirstOrDefault();

            if (dbSchedule == null)
            {
                return new Response<ScheduleDTO>(false, "Schedule not found", null);
            }

            // Same-day-only restriction (PKT = UTC+5): vitals can only be edited via after-fill
            // on the same calendar day the dose was given. DoneAt is the authoritative UTC
            // timestamp set when IsDone was marked; fall back to GivenDate if DoneAt is missing.
            var today = Pkt.NowWall().Date;
            DateTime? visitDate = dbSchedule.DoneAt.HasValue
                ? dbSchedule.DoneAt.Value.AddHours(Pkt.OffsetHours).Date
                : dbSchedule.GivenDate?.Date;

            // Doctor / Manager may add or correct vitals for up to 7 days after the dose was given;
            // a PA stays same-day. Growth reference ranges are always read at the given date, not today.
            var isPaCaller = AuthContext.Current?.Role == "PA";
            var windowDays = isPaCaller ? 0 : 7;

            if (!dbSchedule.IsDone || !visitDate.HasValue || visitDate.Value > today || (today - visitDate.Value).TotalDays > windowDays)
            {
                return new Response<ScheduleDTO>(false, isPaCaller
                    ? "This visit was not completed today. Vitals can only be updated on the same day as the visit."
                    : "Vitals can only be added within 7 days of the vaccine being given.", null);
            }

            dbSchedule.Weight = scheduleDTO.Weight;
            dbSchedule.Height = scheduleDTO.Height;
            dbSchedule.Circle = scheduleDTO.Circle;

            _db.SaveChanges();

            UpsertFollowUpVitalsForToday(dbSchedule, scheduleDTO, visitDate.Value);

            return new Response<ScheduleDTO>(true, "Schedule updated successfully", _mapper.Map<ScheduleDTO>(dbSchedule));
        }

        // Propagates after-fill vitals into today's auto-vaccine FollowUp row (Disease == "Vaccination"),
        // created by autoCreateFollowUp/autoCreateFollowUpForBulk in VacDoc. The row is matched on the
        // dose's visit date (ChildId, CurrentVisitDate.Date == visit day), which is today for a same-day edit. No-op if
        // no such row exists.
        private void UpsertFollowUpVitalsForToday(Schedule dbSchedule, ScheduleDTO scheduleDTO, DateTime today)
        {
            FollowUp? existing = _db.FollowUps
                .Where(f => f.ChildId == dbSchedule.ChildId
                         && f.CurrentVisitDate.HasValue
                         && f.CurrentVisitDate.Value.Date == today
                         && f.Disease == "Vaccination")
                .OrderByDescending(f => f.Id)
                .FirstOrDefault();

            if (existing == null)
            {
                return;
            }

            if (scheduleDTO.Weight.HasValue) existing.Weight = scheduleDTO.Weight;
            if (scheduleDTO.Height.HasValue) existing.Height = scheduleDTO.Height;
            if (scheduleDTO.Circle.HasValue) existing.OFC = scheduleDTO.Circle;

            _db.SaveChanges();
        }

        private Stock? GetLatestStockByBrandAndClinic(long? brandId, long clinicId)
        {
            if (!brandId.HasValue || brandId.Value <= 0 || clinicId <= 0)
            {
                return null;
            }

            if (!IsInventoryEnabledForClinic(clinicId))
            {
                return null;
            }

            var stock = _db.Stocks
                .Include(s => s.Bill)
                .Where(s => s.BrandId == brandId.Value
                    && (s.ClinicId == clinicId || (s.ClinicId == null && s.Bill != null && s.Bill.ClinicId == clinicId)));

            var today = Pkt.Today();

            var stockSelection = stock
                .Where(s => s.Expiry.HasValue && s.Expiry.Value.Date >= today)
                .OrderBy(s => s.Expiry)
                .ThenBy(s => s.Bill.BillDate)
                .ThenBy(s => s.Id)
                .FirstOrDefault();

            stockSelection ??= stock
                .Where(s => s.Expiry.HasValue)
                .OrderBy(s => s.Expiry)
                .ThenBy(s => s.Bill.BillDate)
                .ThenBy(s => s.Id)
                .FirstOrDefault();

            stockSelection ??= stock
                .OrderByDescending(s => s.Bill.BillDate)
                .ThenByDescending(s => s.Id)
                .FirstOrDefault();

            return stockSelection;
        }

        // Returns the active assignment's Id (creating one if needed), or 0 if no
        // assignment exists/could be created. Flushes immediately on create so the
        // returned Id is usable right away by LinkScheduleToAssignment, ahead of the
        // caller's own later SaveChanges()/transaction commit.
        // True when a PA give must NOT create/pin an assignment: the dose carries no money or stock
        // and no open assignment already owns it.
        private bool GiveSkipsAssignment(Schedule dose)
            => VaccineAPI.Services.PaOwnership.SkipsPaOwnership(dose)
               && AssignmentResolver.OpenAssignmentForDose(_db, dose.Id) == null;

        private long EnsurePAAssignment(long childId, long paId, long doctorId, long? clinicId, Schedule dose)
        {
            // Validate doctorId is a real doctor — if caller passed a PA ID by mistake, resolve from child's clinic
            var isRealDoctor = _db.Doctors.Any(d => d.Id == doctorId);
            if (!isRealDoctor)
            {
                doctorId = _db.Clinics
                    .Where(c => c.Id == (clinicId ?? 0))
                    .Select(c => c.DoctorId)
                    .FirstOrDefault();
                if (doctorId <= 0) return 0;
            }

            // Every assignment is its own entity. A dose already pinned by an open assignment
            // belongs to that assignment, whoever gives it.
            var pinnedOwner = AssignmentResolver.OpenAssignmentForDose(_db, dose.Id);
            if (pinnedOwner != null) return pinnedOwner.Id;

            // Otherwise reuse an open assignment of this child+PA only when it already covers the
            // SAME vaccine group (same scheduled Date) — so two doses of one group given one at a
            // time still land in one assignment, but a different group never gets folded into it.
            var groupDate = dose.Date.Date;
            var sameGroup = (from a in _db.PAAssignments
                             join l in _db.PAAssignmentSchedules on a.Id equals l.AssignmentId
                             join sc in _db.Schedules on l.ScheduleId equals sc.Id
                             where a.ChildId == childId && a.PersonalAssistantId == paId
                                   && !a.IsCompleted && !a.IsCancelled && !a.IsCashConfirmedByDoctor
                                   && sc.Date.Date == groupDate
                             orderby a.AssignedAt descending
                             select a.Id).FirstOrDefault();
            if (sameGroup > 0) return sameGroup;

            var newAssignment = new PAAssignment
            {
                ChildId = childId,
                PersonalAssistantId = paId,
                DoctorId = doctorId,
                ClinicId = clinicId,
                AssignedAt = DateTime.UtcNow,
                IsCompleted = false,
                IsAutoCreated = true
            };
            _db.PAAssignments.Add(newAssignment);
            _db.SaveChanges();
            AssignmentAudit.Add(_db, "Created", newAssignment, "PA", paId,
                "Auto-created when the PA gave a vaccine with no open assignment");

            // Fire-and-forget email — same pattern as PAAssignmentController.Create/Reassign.
            // This path auto-creates the assignment silently from the give-vaccine flow, so
            // without this the PA never learns they were assigned.
            var newPa = _db.PersonalAssistant.Find(paId);
            if (newPa != null && !string.IsNullOrEmpty(newPa.Email))
            {
                var assignmentDoctor = _db.Doctors.FirstOrDefault(d => d.Id == doctorId);
                var assignmentSender = EmailSenderResolver.Resolve(assignmentDoctor, _db);
                _ = Task.Run(() => UserEmail.SendEmail(
                    newPa.Email,
                    "A patient has been assigned to you. Please log in to your VacDoc app to view your assignments.",
                    "New Patient Assignment",
                    sender: assignmentSender
                ));
            }

            // Push, unless the PA is the one who just gave the dose (they know).
            if (AuthContext.Current?.PaId != paId)
            {
                var autoKid = _db.Childs.Find(childId);
                VaccineAPI.Services.NotifyHelper.Add(_db, "PaNewAssignment", "PA", paId, "New patient assigned",
                    $"{autoKid?.Name ?? "A patient"} has been assigned to you. Open Assignments to see the visit.", childId, clinicId);
                _db.SaveChanges();
            }

            return newAssignment.Id;
        }

        // Appends a PAAssignmentSchedule row linking scheduleId to assignmentId, if not
        // already linked. No-op if assignmentId is 0 (no assignment exists/was created).
        private void LinkScheduleToAssignment(long assignmentId, long scheduleId)
        {
            if (assignmentId <= 0) return;
            var alreadyLinked = _db.PAAssignmentSchedules
                .Any(l => l.AssignmentId == assignmentId && l.ScheduleId == scheduleId);
            if (!alreadyLinked)
                _db.PAAssignmentSchedules.Add(new PAAssignmentSchedule { AssignmentId = assignmentId, ScheduleId = scheduleId });
        }

        // Audit "given"/"ungiven" for the assignment that owns these doses. knownAssignmentId is
        // the assignment this request just pinned them to (not saved yet, so not visible to a
        // query); otherwise the owner is looked up through the saved pins. Caller saves.
        private void AuditGiveOrUngive(ICollection<Schedule> doses, bool given, long knownAssignmentId, ScheduleDTO dto)
        {
            if (doses.Count == 0) return;
            foreach (var d in doses)
                FinancialAudit.Stamp(_db, given ? "Give" : "Ungive", doctorId: dto.DoctorId, childId: d.ChildId, scheduleId: d.Id,
                    assignmentId: knownAssignmentId > 0 ? knownAssignmentId : (long?)null, claimedPaId: IdentityBinding.ClaimedPaId(dto),
                    detail: new { claimedManagerId = dto.ManagerId });
            var actor = AssignmentAudit.Actor(dto.PaId, dto.ManagerId, dto.DoctorId);
            var action = given ? "Given" : "Ungiven";
            var verb = given ? "given" : "ungiven";
            var known = knownAssignmentId > 0 ? _db.PAAssignments.Find(knownAssignmentId) : null;
            if (known != null)
            {
                var names = doses.Select(s => s.Dose != null ? s.Dose.Name : _db.Doses.Where(d => d.Id == s.DoseId).Select(d => d.Name).FirstOrDefault() ?? "Dose");
                AssignmentAudit.Add(_db, action, known, actor.Type, actor.Type == "DOCTOR" ? known.DoctorId : actor.Id,
                    string.Join(", ", names) + " " + verb, null, new { scheduleIds = doses.Select(s => s.Id).ToList() });
                return;
            }
            AssignmentAudit.AddForDoses(_db, action, doses, verb, actor.Type, actor.Id);
        }

        // v2 §6.5a: a dose is "pre-reset" if it was given before its clinic's StockPeriodStart —
        // frozen historical fact. Ungiving it must never move stock and is doctor-only. Uses the
        // stock clinic the dose was debited against (StockClinicId), falling back to the child's
        // clinic for older rows. If the clinic has no StockPeriodStart set (not cut over), nothing
        // is pre-reset.
        private bool IsPreResetDose(Schedule dbSchedule)
        {
            if (!dbSchedule.GivenDate.HasValue) return false;
            var stockClinicId = dbSchedule.StockClinicId ?? dbSchedule.Child?.ClinicId ?? 0;
            if (stockClinicId <= 0) return false;
            var periodStart = _db.Clinics
                .Where(c => c.Id == stockClinicId).Select(c => c.StockPeriodStart).FirstOrDefault();
            return periodStart.HasValue && dbSchedule.GivenDate.Value.Date < periodStart.Value.Date;
        }

        // Site of administration is constrained by the brand's Route (single source of truth,
        // mirrored on the VacDoc give-UI). Server-authoritative: never trust a client site that is
        // not valid for the route — coerce forced-single routes to their only site, and drop an
        // invalid multi-site value rather than persisting a wrong vaccine→site record.
        private static readonly Dictionary<string, string[]> RouteSites =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "Oral",       new[] { "Oral" } },
            { "Intranasal", new[] { "Intranasal" } },
            { "ID",         new[] { "R Arm", "L Arm" } },
            { "IM",         new[] { "R Thigh", "L Thigh", "R Deltoid", "L Deltoid" } },
            { "SC",         new[] { "R Thigh", "L Thigh", "R Deltoid", "L Deltoid" } },
        };

        // Returns the site to persist given a brand's route and the requested (client) site.
        //  - unknown/empty route → keep whatever was requested (can't validate without a route).
        //  - single-site route   → force the only valid site (ignore client).
        //  - multi-site route    → keep the requested site only if valid, else null (no guessing).
        private string? NormalizeSiteForRoute(string? route, string? requestedSite)
        {
            var site = string.IsNullOrWhiteSpace(requestedSite) ? null : requestedSite.Trim();
            if (string.IsNullOrWhiteSpace(route) || !RouteSites.TryGetValue(route.Trim(), out var valid))
                return site;
            if (valid.Length == 1)
                return valid[0];
            return (site != null && valid.Contains(site, StringComparer.OrdinalIgnoreCase)) ? site : null;
        }

        // Route as stored on the brand (for site validation at give-time).
        private string BrandRoute(long? brandId)
        {
            return _db.Brands.Where(b => b.Id == (brandId ?? 0)).Select(b => b.Route).FirstOrDefault() ?? "";
        }

        private void ApplyStockSourceFields(Schedule dbSchedule, ScheduleDTO scheduleDTO, long clinicId,
            int? consumedStockId = null, bool blankIfNoBatch = false)
        {
            // v2: when the give consumed a specific batch, stamp the certificate lot/expiry from
            // THAT exact batch.
            if (consumedStockId.HasValue)
            {
                var consumed = _db.Stocks.FirstOrDefault(s => s.Id == consumedStockId.Value);
                dbSchedule.Manufacturer = _db.Brands
                    .Where(b => b.Id == (scheduleDTO.BrandId ?? 0)).Select(b => b.Manufacturer).FirstOrDefault() ?? "";
                dbSchedule.Route = _db.Brands
                    .Where(b => b.Id == (scheduleDTO.BrandId ?? 0)).Select(b => b.Route).FirstOrDefault() ?? "";
                dbSchedule.StockClinicId = clinicId;
                if (consumed != null)
                {
                    dbSchedule.Lot = consumed.BatchLot ?? "";
                    dbSchedule.Expiry = consumed.Expiry;
                    dbSchedule.VaccineCost = consumed.StockAmount;
                }
                return;
            }

            // v2 give-at-zero: a consuming brand give that drew from NO batch → leave lot/expiry
            // blank rather than falling back to a depleted/latest batch (no fabrication, §6.3).
            // The operator fills the real batch in later via the label-only correction (§6.3a).
            if (blankIfNoBatch)
            {
                dbSchedule.Manufacturer = _db.Brands
                    .Where(b => b.Id == (scheduleDTO.BrandId ?? 0)).Select(b => b.Manufacturer).FirstOrDefault() ?? "";
                dbSchedule.Route = _db.Brands
                    .Where(b => b.Id == (scheduleDTO.BrandId ?? 0)).Select(b => b.Route).FirstOrDefault() ?? "";
                dbSchedule.Lot = "";
                dbSchedule.Expiry = null;
                dbSchedule.StockClinicId = clinicId;
                return;
            }

            ApplyStockSourceFields(dbSchedule, scheduleDTO.BrandId, scheduleDTO.Lot, scheduleDTO.Expiry, clinicId);
        }

        private void ApplyStockSourceFields(Schedule dbSchedule, long? brandId, string? lot, DateTime? expiry, long clinicId,
            int? consumedStockId, bool blankIfNoBatch)
        {
            // v2 give path: stamp from the exact consumed batch, or blank at give-at-zero.
            if (consumedStockId.HasValue)
            {
                var consumed = _db.Stocks.FirstOrDefault(s => s.Id == consumedStockId.Value);
                dbSchedule.Manufacturer = _db.Brands
                    .Where(b => b.Id == (brandId ?? 0)).Select(b => b.Manufacturer).FirstOrDefault() ?? "";
                dbSchedule.Route = _db.Brands
                    .Where(b => b.Id == (brandId ?? 0)).Select(b => b.Route).FirstOrDefault() ?? "";
                dbSchedule.StockClinicId = clinicId;
                if (consumed != null)
                {
                    dbSchedule.Lot = consumed.BatchLot ?? "";
                    dbSchedule.Expiry = consumed.Expiry;
                    dbSchedule.VaccineCost = consumed.StockAmount;
                }
                return;
            }
            if (blankIfNoBatch)
            {
                dbSchedule.Manufacturer = _db.Brands
                    .Where(b => b.Id == (brandId ?? 0)).Select(b => b.Manufacturer).FirstOrDefault() ?? "";
                dbSchedule.Route = _db.Brands
                    .Where(b => b.Id == (brandId ?? 0)).Select(b => b.Route).FirstOrDefault() ?? "";
                dbSchedule.Lot = "";
                dbSchedule.Expiry = null;
                dbSchedule.StockClinicId = clinicId;
                return;
            }
            ApplyStockSourceFields(dbSchedule, brandId, lot, expiry, clinicId);
        }

        private void ApplyStockSourceFields(Schedule dbSchedule, long? brandId, string? lot, DateTime? expiry, long clinicId)
        {
            dbSchedule.Manufacturer = _db.Brands
                .Where(b => b.Id == (brandId ?? 0))
                .Select(b => b.Manufacturer)
                .FirstOrDefault() ?? "";
            // Route: server-authoritative, always derived from the Brand (client value never trusted).
            dbSchedule.Route = _db.Brands
                .Where(b => b.Id == (brandId ?? 0))
                .Select(b => b.Route)
                .FirstOrDefault() ?? "";
            dbSchedule.Lot = "";
            dbSchedule.Expiry = null;

            var selectedLot = string.IsNullOrWhiteSpace(lot) ? null : lot.Trim();
            var selectedExpiry = expiry.HasValue ? expiry.Value.Date : (DateTime?)null;

            Stock? stock = null;

            if (!string.IsNullOrWhiteSpace(selectedLot))
            {
                var selectedStockQuery = _db.Stocks
                    .Include(s => s.Bill)
                    .Where(s => s.BrandId == (brandId ?? 0)
                        && (s.ClinicId == clinicId || (s.ClinicId == null && s.Bill != null && s.Bill.ClinicId == clinicId)))
                    .Where(s => !string.IsNullOrWhiteSpace(s.BatchLot) && s.BatchLot.Trim() == selectedLot);

                if (selectedExpiry.HasValue)
                {
                    var selectedExpiryDate = selectedExpiry.Value;
                    selectedStockQuery = selectedStockQuery
                        .Where(s => s.Expiry.HasValue && s.Expiry.Value.Date == selectedExpiryDate);
                }

                stock = selectedStockQuery
                    .OrderBy(s => s.Expiry.HasValue ? 0 : 1)
                    .ThenBy(s => s.Expiry)
                    .ThenBy(s => s.Bill.BillDate)
                    .ThenBy(s => s.Id)
                    .FirstOrDefault();
            }

            stock ??= GetLatestStockByBrandAndClinic(brandId, clinicId);

            if (stock != null)
            {
                dbSchedule.Lot = stock.BatchLot ?? "";
                dbSchedule.Expiry = stock.Expiry;
                dbSchedule.VaccineCost = stock.StockAmount;
            }
            dbSchedule.StockClinicId = clinicId;
        }

        private long ResolveClinicIdForStock(long actorId, long fallbackClinicId, long? paId = null)
        {
            // PA acting: resolve to the PA's OWN online clinic (PaAccess.IsOnline), never the
            // doctor's. A multi-clinic PA's online clinic is a separate concept from the
            // doctor's online clinic (Clinic.IsOnline) and must not fall back to it — doing so
            // silently misattributes stock to whatever clinic the doctor happens to have
            // online, unrelated to where the PA is actually working.
            if (paId.HasValue && paId.Value > 0)
            {
                var paOwnOnlineClinicId = _db.PaAccess
                    .Where(p => p.PersonalAssistantId == paId.Value && p.IsOnline)
                    .Select(p => p.ClinicId)
                    .FirstOrDefault();

                if (paOwnOnlineClinicId > 0)
                {
                    return paOwnOnlineClinicId;
                }
            }

            if (actorId > 0)
            {
                var doctorOnlineClinicId = _db.Clinics
                    .Where(c => c.DoctorId == actorId && c.IsOnline)
                    .Select(c => c.Id)
                    .FirstOrDefault();

                if (doctorOnlineClinicId > 0)
                {
                    return doctorOnlineClinicId;
                }

                var paOnlineClinicId = _db.PaAccess
                    .Where(p => p.PersonalAssistantId == actorId && p.IsOnline)
                    .Select(p => p.ClinicId)
                    .FirstOrDefault();

                if (paOnlineClinicId > 0)
                {
                    return paOnlineClinicId;
                }
            }

            return fallbackClinicId;
        }

        private long ResolveClinicIdForUngive(Schedule schedule, long actorId, long fallbackClinicId, long? paId = null)
        {
            var childClinicId = schedule.Child?.ClinicId ?? 0;

            // Best source: the clinic the give's ledger row was booked against. Guessing from the
            // dose's lot/expiry text breaks when that text is blank, stale or from a case-twin brand.
            var ledgerClinicId = _inventory.LiveGiveClinicId(schedule.Id);
            if (ledgerClinicId.HasValue) { return ledgerClinicId.Value; }

            // Otherwise resolve from persisted stock source fields captured at give-time.
            if (schedule.BrandId.HasValue && schedule.BrandId.Value > 0)
            {
                var candidateStocks = _db.Stocks
                    .Include(s => s.Bill)
                    .Where(s => s.BrandId == schedule.BrandId.Value
                        && (s.ClinicId != null || s.BillId != null));

                if (!string.IsNullOrWhiteSpace(schedule.Lot))
                {
                    candidateStocks = candidateStocks.Where(s => s.BatchLot == schedule.Lot);
                }

                if (schedule.Expiry.HasValue)
                {
                    var scheduleExpiryDate = schedule.Expiry.Value.Date;
                    candidateStocks = candidateStocks.Where(s => s.Expiry.HasValue && s.Expiry.Value.Date == scheduleExpiryDate);
                }
                else
                {
                    candidateStocks = candidateStocks.Where(s => !s.Expiry.HasValue);
                }

                // v2: clinic is Stock.ClinicId (opening/transfer rows) else Bill.ClinicId (purchase rows).
                var candidateClinicIds = candidateStocks
                    .Select(s => s.ClinicId != null ? s.ClinicId.Value : (s.Bill != null ? s.Bill.ClinicId : 0))
                    .Where(cid => cid != 0)
                    .Distinct()
                    .ToList();

                if (candidateClinicIds.Count == 1)
                {
                    return candidateClinicIds[0];
                }

                if (childClinicId > 0 && candidateClinicIds.Contains(childClinicId))
                {
                    return childClinicId;
                }

                var actorClinicId = ResolveClinicIdForStock(actorId, childClinicId, paId);
                if (actorClinicId > 0 && candidateClinicIds.Contains(actorClinicId))
                {
                    return actorClinicId;
                }

                if (candidateClinicIds.Count > 0)
                {
                    return candidateClinicIds[0];
                }
            }

            if (childClinicId > 0)
            {
                return childClinicId;
            }

            return fallbackClinicId;
        }

        private bool IsInventoryEnabledForClinic(long clinicId)
        {
            if (clinicId <= 0)
            {
                return true;
            }

            var row = _db.Clinics
                .Where(c => c.Id == clinicId)
                .Select(c => new { c.Doctor.AllowInventory, c.MaintainInventory })
                .FirstOrDefault();

            if (row == null)
            {
                return true;
            }

            // A clinic maintains stock only when the owning doctor allows inventory AND
            // this clinic has opted in via its per-clinic MaintainInventory switch.
            return row.AllowInventory && row.MaintainInventory;
        }

        private bool IsInventoryEnabledForActor(long actorId, long clinicId)
        {
            if (actorId > 0)
            {
                var doctorAllowInventory = _db.Doctors
                    .Where(d => d.Id == actorId)
                    .Select(d => (bool?)d.AllowInventory)
                    .FirstOrDefault();

                if (doctorAllowInventory.HasValue)
                {
                    // Doctor must allow inventory AND the clinic in play must have opted in.
                    // The clinic-level check ANDs the doctor flag with MaintainInventory, so
                    // defer to it for the resolved clinic rather than short-circuiting here.
                    return doctorAllowInventory.Value && IsInventoryEnabledForClinic(clinicId);
                }

                var paOnlineClinicId = _db.PaAccess
                    .Where(p => p.PersonalAssistantId == actorId && p.IsOnline)
                    .Select(p => (long?)p.ClinicId)
                    .FirstOrDefault();

                if (paOnlineClinicId.HasValue && paOnlineClinicId.Value > 0)
                {
                    return IsInventoryEnabledForClinic(paOnlineClinicId.Value);
                }
            }

            return IsInventoryEnabledForClinic(clinicId);
        }

        private static bool IsInfiniteDose(Dose? dose)
        {
            if (dose == null)
            {
                return false;
            }

            if (dose.Vaccine?.isInfinite == true)
            {
                return true;
            }

            var doseName = dose.Name ?? string.Empty;
            return doseName.StartsWith("Flu", StringComparison.OrdinalIgnoreCase)
                || doseName.StartsWith("Typhoid", StringComparison.OrdinalIgnoreCase)
                || doseName.StartsWith("Vitamin A", StringComparison.OrdinalIgnoreCase);
        }

        private void ChangeDueDatesOfInjectedSchedule(ScheduleDTO scheduleDTO, Schedule dbSchedule, string floorPath = MinAgeFloor.PathGive)
        {
            // Only meaningful for an actual give — nothing to re-anchor future doses off of
            // when there's no given date (e.g. an ungive reaching this via the unconditional
            // call site above).
            if (!scheduleDTO.GivenDate.HasValue) return;

            var daysDifference = Convert.ToInt32((scheduleDTO.GivenDate.Value.Date - dbSchedule.Date.Date).TotalDays);
            var dbDose = _db.Doses.Include(x => x.Vaccine).ToList();
            var dbVacc = _db.Vaccines.Include(x => x.Doses).ToList();
            var AllDoses = dbSchedule.Dose.Vaccine.Doses;
            AllDoses = AllDoses.Where(x => x.DoseOrder > dbSchedule.Dose.DoseOrder).OrderBy(x => x.DoseOrder).ToList();
            var previousdosedate = scheduleDTO.GivenDate.Value.Date;
            var floorChild = _db.Childs.AsNoTracking()
                .Where(c => c.Id == dbSchedule.ChildId)
                .Select(c => new { c.DOB, c.Type })
                .FirstOrDefault();
            foreach (var d in AllDoses)
            {
                if (!d.MinGap.HasValue)
                {
                    var skipSchedule = _db.Schedules
                        .Where(x => x.ChildId == dbSchedule.ChildId && x.DoseId == d.Id)
                        .FirstOrDefault();
                    if (skipSchedule != null)
                        previousdosedate = skipSchedule.Date.Date;
                    continue;
                }

                var minimumGap = d.MinGap.Value;

                var TargetSchedule = _db.Schedules
                    .Where(x => x.ChildId == dbSchedule.ChildId && x.DoseId == d.Id)
                    .FirstOrDefault();
                if (TargetSchedule != null)
                {
                    // BUG-6: never rewrite the date of a dose that was already given. An
                    // administered dose's date is history, not a plan. Skip it, and anchor the
                    // next dose's gap off its real GivenDate (consistent with the give-time
                    // MinGap check, which measures from the previous dose's GivenDate).
                    if (TargetSchedule.IsDone)
                    {
                        previousdosedate = (TargetSchedule.GivenDate ?? TargetSchedule.Date).Date;
                        continue;
                    }

                    // BUG-2: compare DATES, not a raw day-count against a coded MinGap
                    // (406 = 6 months, not 406 days). Decode the floor first, then move the
                    // dose forward ONLY if it is genuinely earlier than that floor, and only
                    // as far as the floor. An already-valid (wider) gap is left untouched.
                    var minGapFloor = calculateDate(previousdosedate, minimumGap).Date;
                    if (floorChild != null && !IsInfiniteDose(d))
                    {
                        // Min-age floor (SCHEDULE_MINAGE_FLOOR_SPEC.md): a row the gap rule moves lands
                        // on max(gap date, DOB + MinAge). Rows already meeting the gap are untouched.
                        var kept = MinAgeFloor.ForMovedDose(_db, floorPath, dbSchedule.ChildId, floorChild.Type,
                            floorChild.DOB, d, TargetSchedule.Id, TargetSchedule.Date, minGapFloor);
                        if (kept != TargetSchedule.Date.Date)
                            TargetSchedule.Date = kept;
                    }
                    else if (TargetSchedule.Date.Date < minGapFloor)
                    {
                        TargetSchedule.Date = minGapFloor;
                    }
                    previousdosedate = TargetSchedule.Date.Date;
                }
            }
        }

        // Step 6 — ungive cascade. -----------------------------------------------------------
        // A later dose of the same vaccine that is still given (disease entries and repeating
        // doses are exempt: they have no position in the chain). `excludeIds` are schedules being
        // ungiven in the same bulk request.
        private Schedule? FindLaterGivenDose(Schedule ungiving, ICollection<long>? excludeIds)
        {
            var dose = ungiving.Dose;
            if (dose == null || !dose.DoseOrder.HasValue || IsInfiniteDose(dose) || ungiving.IsDisease == true)
                return null;
            var vaccineId = dose.VaccineId;
            var order = dose.DoseOrder.Value;
            var later = _db.Schedules
                .Include(x => x.Dose)
                .Where(x => x.ChildId == ungiving.ChildId
                    && x.Id != ungiving.Id
                    && x.IsDone
                    && x.IsDisease != true
                    && x.Dose.VaccineId == vaccineId
                    && x.Dose.DoseOrder > order)
                .OrderBy(x => x.Dose.DoseOrder)
                .AsEnumerable()
                .FirstOrDefault(x => excludeIds == null || !excludeIds.Contains(x.Id));
            return later;
        }

        private static string LaterDoseGivenMessage(Schedule later)
        {
            var name = later.Dose?.Name;
            if (string.IsNullOrWhiteSpace(name)) name = later.Dose?.Vaccine?.Name;
            if (string.IsNullOrWhiteSpace(name)) name = "A later dose of this vaccine";
            return name + " is already given. Ungive it first, then ungive this dose.";
        }

        // Giving a dose pushes later undone doses of the vaccine out to GivenDate + MinGap
        // (ChangeDueDatesOfInjectedSchedule). Ungiving must take that push back, otherwise the
        // child is told to return later than the schedule requires. Only rows sitting EXACTLY on
        // the pushed date are moved — anything else was planned or hand-set by the doctor and is
        // left alone. Given doses are never touched. Moved rows land on
        // max(DOB + MinAge, ungiven dose's planned date + MinGap), chained down the vaccine.
        private void UndoDownstreamPushAfterUngive(Schedule ungiven, DateTime oldGivenDate)
        {
            var dose = ungiven.Dose;
            if (dose == null || !dose.DoseOrder.HasValue || IsInfiniteDose(dose) || ungiven.IsDisease == true)
                return;
            var dob = (ungiven.Child ?? _db.Childs.First(c => c.Id == ungiven.ChildId)).DOB;

            var laterDoses = _db.Doses
                .Where(x => x.VaccineId == dose.VaccineId && x.DoseOrder > dose.DoseOrder)
                .OrderBy(x => x.DoseOrder)
                .ToList();

            var oldAnchor = oldGivenDate.Date;
            var newAnchor = ungiven.Date.Date;
            foreach (var d in laterDoses)
            {
                var s = _db.Schedules.FirstOrDefault(x => x.ChildId == ungiven.ChildId && x.DoseId == d.Id);
                if (s == null) continue;

                var before = s.Date.Date;
                if (s.IsDone)
                {
                    oldAnchor = newAnchor = (s.GivenDate ?? s.Date).Date;
                    continue;
                }
                if (d.MinGap.HasValue && before == calculateDate(oldAnchor, d.MinGap.Value).Date)
                {
                    var restored = calculateDate(newAnchor, d.MinGap.Value).Date;
                    var minAgeDate = calculateDate(dob, d.MinAge).Date;
                    if (restored < minAgeDate) restored = minAgeDate;
                    s.Date = restored;
                }
                oldAnchor = before;
                newAnchor = s.Date.Date;
            }
        }

        // Date for a dose being ADDED to an existing child's schedule: DOB + MinAge, floored at
        // the previous dose's real GivenDate (or planned Date if not yet given) + MinGap. Without
        // the floor, a late-registered child whose earlier dose was just given gets the new dose
        // planned years before it. `pending` carries dates of doses added earlier in the same
        // batch that are not saved yet (dose id -> date).
        private DateTime CalculateAddedDoseDate(Child dbChild, Dose dbDose, Dictionary<long, DateTime> pending = null)
        {
            // Customize / Travel patients (adults, blank schedules) have no age-based timeline:
            // DOB + MinAge lands decades in the past as a phantom "overdue" row, so start from today (PKT).
            var isAgeBased = string.IsNullOrEmpty(dbChild.Type) || string.Equals(dbChild.Type, "regular", StringComparison.OrdinalIgnoreCase);
            var date = isAgeBased ? calculateDate(dbChild.DOB, dbDose.MinAge) : Pkt.NowWall().Date;
            if (!dbDose.MinGap.HasValue || !dbDose.DoseOrder.HasValue) return date;

            var prevDose = _db.Doses
                .Where(x => x.VaccineId == dbDose.VaccineId && x.DoseOrder < dbDose.DoseOrder)
                .OrderByDescending(x => x.DoseOrder)
                .Select(x => new { x.Id })
                .ToList() // materialize: the predicate below runs its own query, which MySqlConnector rejects while this reader is open
                .Select(x => (long?)x.Id)
                .FirstOrDefault(id => pending != null && pending.ContainsKey(id.Value)
                    || _db.Schedules.Any(s => s.ChildId == dbChild.Id && s.DoseId == id.Value));
            if (!prevDose.HasValue) return date;

            DateTime anchor;
            if (pending != null && pending.TryGetValue(prevDose.Value, out var pendingDate))
                anchor = pendingDate;
            else
            {
                var prev = _db.Schedules.First(s => s.ChildId == dbChild.Id && s.DoseId == prevDose.Value);
                anchor = (prev.IsDone ? (prev.GivenDate ?? prev.Date) : prev.Date);
            }

            var floor = calculateDate(anchor.Date, dbDose.MinGap.Value).Date;
            return date.Date < floor ? floor : date;
        }

        // [HttpPost]
        // public Response<IEnumerable<ScheduleDTO>> Post(IEnumerable<ScheduleDTO> dsDTOS)
        // {
        //     foreach (var SchedueDTO in dsDTOS)
        //     {
        //         if (String.IsNullOrEmpty(SchedueDTO.DiseaseYear))
        //             SchedueDTO.DiseaseYear = "";

        //         var dbChild = _db.Childs.Where(x => x.Id == SchedueDTO.ChildId).FirstOrDefault();
        //         var dbDose = _db.Doses.Where(x => x.Id == SchedueDTO.DoseId).FirstOrDefault();
        //         SchedueDTO.Date = calculateDate(dbChild.DOB, dbDose.MinAge);
        //         Schedule SchduleDB = _mapper.Map<Schedule>(SchedueDTO);

        //         //  SchduleDB.Date = calculateDate(dbChild.DOB , dbDose.MinAge);
        //         _db.Schedules.Add(SchduleDB);
        //         _db.SaveChanges();
        //         SchedueDTO.Id = SchduleDB.Id;
        //     }
        //     return new Response<IEnumerable<ScheduleDTO>>(true, null, dsDTOS);
        // }
        [Owns(OwnerKind.Child, "ChildId")]
        [HttpPost]
        public Response<IEnumerable<ScheduleDTO>> Post(IEnumerable<ScheduleDTO> dsDTOS)
        {
            var dtoList = dsDTOS.ToList();

            // PA permission check — read PaId from first item (all items share the same caller)
            var firstPaId = dtoList.FirstOrDefault(x => x.PaId.HasValue)?.PaId;
            if (firstPaId.HasValue)
            {
                var paPerm = _db.PaPermissions.FirstOrDefault(p => p.PaId == firstPaId.Value);
                if (paPerm == null || !paPerm.AddVaccineToPatientRecord)
                    return new Response<IEnumerable<ScheduleDTO>>(false, "You do not have permission to add vaccines to the schedule.", null);
            }

            // Process each vaccine's doses in DoseOrder so a dose is floored against an earlier
            // dose of the same batch (saved one iteration before it) regardless of the order the
            // picker happened to send them in. Response keeps the caller's order.
            var batchDoseIds = dtoList.Select(x => (long)x.DoseId).Distinct().ToList();
            var batchDoses = _db.Doses.Where(d => batchDoseIds.Contains(d.Id)).ToDictionary(d => d.Id);
            var orderedDtos = dtoList
                .OrderBy(x => batchDoses.TryGetValue(x.DoseId, out var bd) ? bd.VaccineId : long.MaxValue)
                .ThenBy(x => batchDoses.TryGetValue(x.DoseId, out var bd2) ? (bd2.DoseOrder ?? int.MaxValue) : int.MaxValue)
                .ToList();

            // The whole batch is one transaction: a failure on any dose rolls back the doses saved
            // before it, so a failed attempt can't leave half a batch behind for the retry to stack on.
            using var tx = _db.Database.BeginTransaction();
            try
            {
                foreach (var scheduleDTO in orderedDtos)
                {
                    if (String.IsNullOrEmpty(scheduleDTO.DiseaseYear))
                        scheduleDTO.DiseaseYear = "";

                    var dbChild = _db.Childs.FirstOrDefault(x => x.Id == scheduleDTO.ChildId);
                    var dbDose = _db.Doses.Include(x => x.Vaccine).FirstOrDefault(x => x.Id == scheduleDTO.DoseId);
                    // Already on the child's schedule (earlier request, retry, or repeated in this batch):
                    // reuse that row, never add a second one.
                    var existingRow = FindExistingScheduleForAdd(scheduleDTO.ChildId, dbDose, scheduleDTO.DoseId);
                    if (existingRow != null)
                    {
                        scheduleDTO.Id = existingRow.Id;
                        continue;
                    }
                    // Repeating doses (Flu/Typhoid/Vitamin A) have no age position: anchoring on DOB leaves
                    // a decades-old "overdue" phantom row, so they start from today (PKT) instead.
                    scheduleDTO.Date = IsInfiniteDose(dbDose)
                        ? Pkt.NowWall().Date
                        : CalculateAddedDoseDate(dbChild, dbDose);
                    if (string.IsNullOrEmpty(scheduleDTO.Expiry?.ToString()))
                    {
                        scheduleDTO.Expiry = null;
                    }
                    Schedule scheduleDB = _mapper.Map<Schedule>(scheduleDTO);
                    _db.Schedules.Add(scheduleDB);

                    if (scheduleDTO.PaId.HasValue)
                    {
                        var doseName = dbDose?.Name ?? dbDose?.Vaccine?.Name ?? $"Dose {scheduleDTO.DoseId}";
                        _db.PaActivityLogs.Add(new PaActivityLog
                        {
                            PaId = scheduleDTO.PaId.Value,
                            DoctorId = VaccineAPI.Services.PaDoctor.Resolve(_db, scheduleDTO.PaId, scheduleDTO.ManagerId, scheduleDTO.DoctorId),
                            ClinicId = null,
                            PatientId = scheduleDTO.ChildId,
                            ActionCode = "SCHEDULE_ADD_VACCINE",
                            Description = $"Added {doseName} to schedule for patient {scheduleDTO.ChildId}",
                            Notes = "",
                            IsReversal = false,
                            ActionDate = DateTime.UtcNow
                        });
                    }

                    _db.SaveChanges();
                    scheduleDTO.Id = scheduleDB.Id;
                }
                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }
            return new Response<IEnumerable<ScheduleDTO>>(true, null, dtoList);
        }
        [Owns(OwnerKind.Child, "ChildId")]
        [Owns(OwnerKind.Doctor, "DoctorId")]
        [HttpPost("regular")]
        public IActionResult AddSchedule(long DoctorId, long ChildId)
        {
            try
            {
                var dbDoses = _db.DoctorSchedules
                    .Where(ds => ds.DoctorId == DoctorId)
                    .Select(ds => ds.Dose)
                    .ToList();

                var dbChild = _db.Childs.FirstOrDefault(x => x.Id == ChildId);

                if (dbChild == null)
                {
                    return NotFound("Child not found");
                }

                var existingDoseIds = _db.Schedules
                    .Where(x => x.ChildId == ChildId)
                    .Select(x => x.DoseId)
                    .ToHashSet();

                List<ScheduleDTO> schedulesDTO = new List<ScheduleDTO>();
                var pendingDates = new Dictionary<long, DateTime>();
                foreach (var dbDose in dbDoses.OrderBy(d => d.VaccineId).ThenBy(d => d.DoseOrder))
                {
                    if (existingDoseIds.Contains((int)dbDose.Id))
                        continue;

                    ScheduleDTO scheduleDTO = new ScheduleDTO
                    {
                        Id = 0, // Assuming Id is auto-generated by the database
                        Date = CalculateAddedDoseDate(dbChild, dbDose, pendingDates),
                        ChildId = dbChild.Id,
                        DoseId = (int)dbDose.Id,
                        // Set other properties here if needed
                    };
                    pendingDates[dbDose.Id] = scheduleDTO.Date;

                    schedulesDTO.Add(scheduleDTO);
                }

                // Map ScheduleDTO to Schedule entities using AutoMapper
                List<Schedule> schedules = _mapper.Map<List<Schedule>>(schedulesDTO);

                // Add schedules to the database context
                _db.Schedules.AddRange(schedules);
                _db.SaveChanges(); // Save changes to the database

                return Ok(schedulesDTO); // Return DTOs or entities as needed
            }
            catch (Exception ex)
            {
                // Log the exception or return an error response
                return StatusCode(500, $"An error occurred: {ex.Message}");
            }
        }

        [Owns(OwnerKind.Child, "ChildId")]
        [HttpPost("bulk-brand")]
        public Response<List<ScheduleDTO>> GetVaccineBrands(ScheduleDTO scheduleDto)
        {
            {
                var dbSchedule = _db.Schedules
                    .Include(x => x.Dose)
                    .ThenInclude(x => x.Vaccine)
                    .Where(x =>x.Date.Date == scheduleDto.Date.Date && x.ChildId == scheduleDto.ChildId)
                    .ToList();
                var dbDose = _db.Doses.Include(x => x.Vaccine).ToList();
                var dbVacc = _db.Vaccines.Include(x => x.Doses).ToList();
                var vaccineIds = dbSchedule
                    .Select(x => x.Dose.VaccineId)
                    .Distinct()
                    .ToList();

                var vaccineBrandMap = _db.VaccineBrands
                    .Where(vb => vaccineIds.Contains(vb.VaccineId))
                    .Join(_db.Brands, vb => vb.BrandId, b => b.Id, (vb, b) => new { vb.VaccineId, Brand = b })
                    .ToList()
                    .GroupBy(x => x.VaccineId)
                    .ToDictionary(
                        x => x.Key,
                        x => _mapper.Map<List<BrandDTO>>(x.Select(y => y.Brand).Distinct().OrderBy(y => y.Name).ToList())
                    );

                List<ScheduleDTO> scheduleDTOs = new List<ScheduleDTO>();
                foreach (var schedule in dbSchedule)
                {
                    ScheduleDTO scheduleDTO = new ScheduleDTO();
                    scheduleDTO.Dose = _mapper.Map<DoseDTO>(schedule.Dose);
                    scheduleDTO.Id = schedule.Id;
                    if (vaccineBrandMap.TryGetValue(schedule.Dose.VaccineId, out var suggestedBrands))
                    {
                        scheduleDTO.Brands = suggestedBrands;
                    }
                    else
                    {
                        scheduleDTO.Brands = new List<BrandDTO>();
                    }
                    scheduleDTO.BrandId = schedule.BrandId;
                    var child = _db.Childs.Where(x => x.Id == schedule.ChildId).FirstOrDefault(); //child
                    var ClinicId = child.ClinicId;
                    var clinic = _db.Clinics.Where(x => x.Id == ClinicId).FirstOrDefault(); //clinic
                    var doctorId = clinic.DoctorId;

                    var brandAmount = _db.BrandAmounts
                        .Where(x => x.BrandId == schedule.BrandId && x.DoctorId == doctorId && x.Clinic.IsOnline == true)
                        .FirstOrDefault();
                    if (brandAmount != null)
                        scheduleDTO.Amount = brandAmount?.SalePrice;
                    else
                        scheduleDTO.Amount = schedule.Amount?? 0;
                    scheduleDTO.Date = schedule.Date;
                    scheduleDTO.GivenDate = schedule.GivenDate ?? default;
                    scheduleDTO.InvoiceDate = schedule.GivenDate;
                    scheduleDTO.IsDone = schedule.IsDone;
                    scheduleDTO.InvoiceSubmissionId = schedule.InvoiceSubmissionId; // the invoice page must know whether THIS visit has an invoice
                    scheduleDTO.Validity = schedule.Validity ?? schedule.Dose.Vaccine.Validity;
                    scheduleDTOs.Add(scheduleDTO);
                }

                return new Response<List<ScheduleDTO>>(true, null, scheduleDTOs);
            }
        }

        [Owns(OwnerKind.Child, "ChildId")]
        [HttpPost("add-vacation")]
        public Response<ScheduleDTO> AddVacations(ScheduleDTO obj)
        {
            foreach (var clinic in obj.Clinics)
            {
                var dbSchedules = _db.Schedules
                    .Where(
                        x =>
                            x.Child.ClinicId == clinic.Id
                            && x.Date.Date >= obj.FromDate.Date
                            && x.Date.Date <= obj.ToDate.Date
                    )
                    .ToList();

                foreach (Schedule schedule in dbSchedules)
                {
                    schedule.Date = obj.ToDate.AddDays(1);
                    _db.SaveChanges();
                }
            }

            return new Response<ScheduleDTO>(
                true,
                "Vacations are considered and appointments are moved to "
                    + obj.ToDate.AddDays(1).ToString("dd-MM-yyy")
                    + " date.",
                null
            );
        }

        [Owns(OwnerKind.Child, "ChildId")]
        [HttpPut("BulkReschedule")]
        public Response<ScheduleDTO> BulkReschedule(
            ScheduleDTO scheduleDTO,
            [FromQuery] bool ignoreMaxAgeRule = false,
            [FromQuery] bool ignoreMinAgeFromDOB = false,
            [FromQuery] bool ignoreMinGapFromPreviousDose = false,
            [FromQuery] bool isParent = false
        )
            => InOneTransaction(() => BulkRescheduleCore(
                scheduleDTO, ignoreMaxAgeRule, ignoreMinAgeFromDOB, ignoreMinGapFromPreviousDose, isParent));

        private Response<ScheduleDTO> BulkRescheduleCore(
            ScheduleDTO scheduleDTO,
            bool ignoreMaxAgeRule,
            bool ignoreMinAgeFromDOB,
            bool ignoreMinGapFromPreviousDose,
            bool isParent
        )
        {
            if (isParent)
            {
                ignoreMaxAgeRule = false;
                ignoreMinAgeFromDOB = false;
                ignoreMinGapFromPreviousDose = false;
            }
            // Step 5 — PA cannot bypass ignore flags on reschedule
            if (scheduleDTO.PaId.HasValue)
            {
                ignoreMaxAgeRule = false;
                ignoreMinAgeFromDOB = false;
                ignoreMinGapFromPreviousDose = false;
            }
            var dbSchedule = _db.Schedules
                .Include(x => x.Dose)
                .Include(x => x.Child)
                .Where(x => x.Id == scheduleDTO.Id)
                .FirstOrDefault();

            if (dbSchedule == null)
                return new Response<ScheduleDTO>(false, "Schedule not found", null);

            var dbSchedules = _db.Schedules
                .Include(x => x.Dose)
                .Include(x => x.Child)
                .Where(
                    x =>
                        x.Date.Date == dbSchedule.Date.Date  // by day: old rows can still carry a time
                        && x.ChildId == dbSchedule.ChildId
                        && x.IsDone == false
                )
                .ToList();
            var dbDose = _db.Doses.Include(x => x.Vaccine).ToList();
            var dbVacc = _db.Vaccines.Include(x => x.Doses).ToList();

            // Per-dose outcome: a dose blocked by its own rules (e.g. an infinite dose past its
            // Max Age) is skipped and reported; it must not block its valid siblings. A rule
            // failure returns before any date is changed, so a skipped row leaves nothing
            // half-applied. The whole call runs in one transaction (see BulkReschedule).
            var blocked = new List<string>();
            string? firstMessage = null;
            var moved = 0;
            var movedIds = new List<long>();

            foreach (var schedule in dbSchedules)
            {
                var message = ChangeDueDatesOfSchedule(
                    scheduleDTO,
                    _db,
                    schedule,
                    "bulk",
                    ignoreMaxAgeRule,
                    ignoreMinAgeFromDOB,
                    ignoreMinGapFromPreviousDose
                );
                if (message == "ok")
                {
                    moved++;
                    movedIds.Add(schedule.Id);
                    continue;
                }
                firstMessage ??= message;
                var reason = message.Replace("Cannot reschedule to your selected date: ", "");
                blocked.Add(schedule.Dose.Name + " (" + reason + ")");
            }

            if (moved == 0)
                return new Response<ScheduleDTO>(false, firstMessage ?? "Nothing to reschedule.", null)
                { RuleCode = firstMessage == null ? null : RuleCodeForRescheduleMessage(firstMessage) };

            SyncAssignmentTargetDate(movedIds, scheduleDTO.Date);

            if (blocked.Count == 0)
                return new Response<ScheduleDTO>(true, "schedule updated successfully.", null);

            return new Response<ScheduleDTO>(
                true,
                moved + " of " + dbSchedules.Count + " moved. Not moved: " + string.Join("; ", blocked),
                null
            );
        }

        // Restores stock for one dose being ungiven through the bulk endpoint. Returns a failure
        // response, or null when the restore succeeded (or there was nothing to restore).
        private Response<ScheduleDTO>? BulkUngiveRestore(Schedule schedule, ScheduleDTO scheduleDTO, long previousBrandId)
        {
            var ungiveClinicId = ResolveClinicIdForUngive(schedule, scheduleDTO.DoctorId,
                schedule.Child != null ? schedule.Child.ClinicId : 0, scheduleDTO.PaId);

            if (ungiveClinicId > 0)
            {
                var ungiveInventoryEnabled = IsInventoryEnabledForActor(scheduleDTO.DoctorId, ungiveClinicId);
                if (ungiveInventoryEnabled)
                {
                    var ungiveDoctorId = _db.Clinics
                        .Where(c => c.Id == ungiveClinicId)
                        .Select(c => c.DoctorId)
                        .FirstOrDefault();

                    if (ungiveDoctorId <= 0)
                    {
                        return new Response<ScheduleDTO>(false,
                            $"Unable to resolve inventory owner doctor for rollback clinic {ungiveClinicId} (schedule {schedule.Id}).", null);
                    }

                    var ungiveInventory = _db.BrandAmounts
                        .Where(b => b.BrandId == previousBrandId
                                 && b.DoctorId == ungiveDoctorId
                                 && b.ClinicId == ungiveClinicId)
                        .FirstOrDefault();

                    if (ungiveInventory == null)
                    {
                        // Never silently skip a stock restore — that leaves the dose
                        // ungiven with nothing credited back, a permanent invisible gap.
                        return new Response<ScheduleDTO>(false,
                            $"Inventory row not found for brand {previousBrandId} at clinic {ungiveClinicId} (schedule {schedule.Id}).", null);
                    }

                    // UnadministerBulkSync mirrors the original give (restores
                    // only if that give actually consumed); safe to call even
                    // for OHF/historical/pre-reset gives (it no-ops the stock).
                    // scheduleDTO.GivenDate isn't sent on an ungive request — use the
                    // dose's own recorded given date for the ledger event.
                    var ungiveEventDate = scheduleDTO.GivenDate ?? schedule.GivenDate ?? DateTime.UtcNow;
                    _inventory.UnadministerBulkSync(ungiveInventory, ungiveClinicId, previousBrandId, schedule.Id, ungiveEventDate, scheduleDTO.PaId);
                }
            }
        
            return null;
        }

        [Owns(OwnerKind.Child, "ChildId")]
        [HttpPut("update-bulk-injection")]
        public Response<ScheduleDTO> UpdateBulkInjection(ScheduleDTO scheduleDTO)
            => InOneTransaction(() => { IdentityBinding.Bind(_db, scheduleDTO); return UpdateBulkInjectionCore(scheduleDTO); }, scheduleDTO);

        private Response<ScheduleDTO> UpdateBulkInjectionCore(ScheduleDTO scheduleDTO)
        {
            var dbSchedule = _db.Schedules
                .Where(x => x.Id == scheduleDTO.Id)
                .Include(x => x.Child)
                .Include(x => x.Dose)
                .ThenInclude(x => x.Vaccine)
                .FirstOrDefault();

            if (dbSchedule == null)
            {
                return new Response<ScheduleDTO>(false, "Schedule not found", null);
            }

            // Fetch all schedules for the child on the same date with proper includes
            var dbChildSchedules = _db.Schedules
                .Include(x => x.Dose)
                .ThenInclude(x => x.Vaccine)
                .Where(x => x.ChildId == dbSchedule.ChildId 
                         && x.Date.Date == dbSchedule.Date.Date  // Compare only date part, ignore time
                         && x.IsSkip != true)
                .ToList();

            // PA/Manager bulk counter + ownership pre-check: verify before mutating any row.
            // Manager shares PA's strictness here (capped like PA, not uncapped like Doctor).
            bool bulkIsNonDoctorActor = scheduleDTO.PaId.HasValue || scheduleDTO.ManagerId.HasValue;
            if (bulkIsNonDoctorActor)
            {
                // Server-side bulk give/ungive permission gate — BulkGiveVaccines/
                // BulkUngiveVaccines (PA) or CanGiveVaccine (Manager). Same identity
                // verification as the single-give path; see CheckGiveUngivePermission.
                var bulkPermError = CheckGiveUngivePermission(
                    scheduleDTO.PaId, scheduleDTO.ManagerId,
                    scheduleDTO.CallerUserId, scheduleDTO.SecurityStamp,
                    isGive: scheduleDTO.IsDone == true, isBulk: true, childId: dbSchedule.ChildId);
                if (bulkPermError != null)
                    return bulkPermError;

                var today = Pkt.NowWall().Date;
                foreach (var checkSchedule in dbChildSchedules)
                {
                    if (scheduleDTO.IsDone == false && checkSchedule.IsDone == true)
                    {
                        if (VisitReversal.IsPaOrManager(scheduleDTO.PaId, scheduleDTO.ManagerId))
                        {
                            if (VisitReversal.StaffUngiveOnConfirmedInvoice(_db, checkSchedule))
                            {
                                _blockedUngive = VisitReversal.BlockedUngiveLog(_db, scheduleDTO.PaId, scheduleDTO.ManagerId, scheduleDTO.DoctorId, checkSchedule, "invoice already confirmed by the doctor");
                                return new Response<ScheduleDTO>(false, VisitReversal.StaffUngiveConfirmedMsg, null);
                            }
                            if (VisitReversal.PaUngiveBlocked(_db, checkSchedule))
                            {
                                _blockedUngive = VisitReversal.BlockedUngiveLog(_db, scheduleDTO.PaId, scheduleDTO.ManagerId, scheduleDTO.DoctorId, checkSchedule, "invoice or payment exists");
                                return new Response<ScheduleDTO>(false, VisitReversal.PaUngiveAfterPaymentMsg, null);
                            }
                        }
                        if (!scheduleDTO.PaId.HasValue && !scheduleDTO.ManagerId.HasValue
                            && UngiveReversalGuard.DoctorUngiveWouldDeleteConfirmedInvoice(_db, checkSchedule))
                            return new Response<ScheduleDTO>(false, UngiveReversalGuard.ConfirmedInvoiceUngiveMsg, null);
                        if (checkSchedule.UngiveCount >= 2)
                            return new Response<ScheduleDTO>(false, "One or more vaccines have already been ungiven twice. Contact the doctor.", null);
                        bool ownsGive = scheduleDTO.PaId.HasValue
                            ? checkSchedule.GivenByPaId == scheduleDTO.PaId
                            : checkSchedule.GivenByManagerId == scheduleDTO.ManagerId;
                        if (!ownsGive)
                            return new Response<ScheduleDTO>(false, "You can only undo your own actions.", null);
                        if (!checkSchedule.DoneAt.HasValue || checkSchedule.DoneAt.Value.AddHours(Pkt.OffsetHours).Date != today)
                            return new Response<ScheduleDTO>(false, "You can only undo actions performed today.", null);
                    }
                    if (scheduleDTO.IsDone == true && checkSchedule.IsDone == false && checkSchedule.GiveCount >= 2)
                        return new Response<ScheduleDTO>(false, "One or more vaccines have already been given twice. Contact the doctor.", null);
                }
            }

            // Step 6: bulk ungive may not leave a later dose of the same vaccine given. Doses in
            // this batch are being ungiven together, so they don't count as "later given".
            if (scheduleDTO.IsDone == false)
            {
                var batchUngiveIds = dbChildSchedules.Where(x => x.IsDone).Select(x => x.Id).ToList();
                foreach (var ungiving in dbChildSchedules.Where(x => x.IsDone))
                {
                    var laterGiven = FindLaterGivenDose(ungiving, batchUngiveIds);
                    if (laterGiven != null)
                        return new Response<ScheduleDTO>(false, LaterDoseGivenMessage(laterGiven), null);
                }
            }

            // A bulk GIVE gives only what is still due on this date. Doses already given (a dose
            // added to a visit after the others were given, a single give, a second person on a
            // stale page) are not part of it: without this they were re-stamped with the new
            // GivenDate, DoneAt, GivenByPaId, PaymentCollectorPaId, PaymentMode, OnlineService and
            // IsPaymentApproved=false, re-validated against the new date, and (web, which sends
            // their brand rows) had lot/expiry re-stamped or their brand swapped. Dropped here,
            // before every check and write, together with their brand rows. Ungive is unchanged.
            if (scheduleDTO.IsDone == true)
            {
                var alreadyGivenIds = dbChildSchedules.Where(x => x.IsDone).Select(x => x.Id).ToHashSet();
                if (alreadyGivenIds.Count > 0)
                {
                    dbChildSchedules = dbChildSchedules.Where(x => !x.IsDone).ToList();
                    scheduleDTO.ScheduleBrands = (scheduleDTO.ScheduleBrands ?? new List<ScheduleBrandDTO>())
                        .Where(b => !alreadyGivenIds.Contains(b.ScheduleId)).ToList();
                }
                // Nothing left (double submit, or someone else gave them first): change nothing.
                if (dbChildSchedules.Count == 0)
                    return new Response<ScheduleDTO>(true, "These doses were already given. Nothing was changed.", null);
            }
            var bulkUngiven = new List<(Schedule Schedule, DateTime OldGiven)>();
            var bulkChanged = new List<Schedule>();   // doses given/ungiven by THIS batch (audit)

            // Disease rows (Chicken Pox / Hepatitis A "had the disease, not the vaccine") in this
            // batch — resolved once, by ScheduleId, and reused everywhere below. A batch can mix a
            // disease row with real injected doses in the same visit: the shared GivenDate and its
            // age/gap validation apply only to the real doses; a disease row is excluded from all
            // of it and keeps no GivenDate. isDiseaseSchedule(id) is false for any schedule not
            // actually part of this submission's ScheduleBrands (i.e. untouched siblings loaded
            // into dbChildSchedules only for their own unrelated validation).
            bool IsDiseaseSchedule(long scheduleId) => scheduleDTO.ScheduleBrands
                .Any(x => x.ScheduleId == scheduleId && x.IsDisease == true);
            bool allSelectedAreDisease = scheduleDTO.ScheduleBrands.Count > 0
                && scheduleDTO.ScheduleBrands.All(x => x.IsDisease == true);

            // BUG-16 (bulk) — mirror the single-give guard: a bulk give must carry a real
            // GivenDate before any of the age/gap checks below trust it. Skipped only when EVERY
            // row in this submission is a disease row — a mixed batch still needs a real date for
            // its non-disease doses.
            if (scheduleDTO.IsDone == true && !scheduleDTO.GivenDate.HasValue && !allSelectedAreDisease)
            {
                return new Response<ScheduleDTO>(false,
                    "The given date is invalid — it must be after the child's date of birth.", null);
            }

            // A bulk give may not predate the child's birth. Same-day (birth doses) is allowed.
            if (scheduleDTO.IsDone == true && !allSelectedAreDisease
                && scheduleDTO.GivenDate!.Value.Date < dbSchedule.Child.DOB.Date)
            {
                return new Response<ScheduleDTO>(false,
                    "The given date cannot be before the child's date of birth (" + dbSchedule.Child.DOB.ToString("dd-MM-yyyy") + ").", null);
            }

            // Step 4 — MinAge, MaxAge, Brand.MinAge and MinGap checks for bulk give (accumulate all errors)
            bool bulkGraceApplied = false;
            var bulkGraceMessages = new System.Collections.Generic.List<string>();
            if (scheduleDTO.IsDone == true && !allSelectedAreDisease)
            {
                var bulkErrors = new System.Collections.Generic.List<string>();
                foreach (var chk in dbChildSchedules)
                {
                    if (IsDiseaseSchedule(chk.Id)) continue;

                    var chkDose = _db.Doses.FirstOrDefault(x => x.Id == chk.DoseId);
                    if (chkDose == null) continue;

                    // Dose.MinAge
                    if (!scheduleDTO.IgnoreMinAgeAtGiveTime && chkDose.MinAge > 0)
                    {
                        var child = _db.Childs.FirstOrDefault(x => x.Id == chk.ChildId);
                        if (child != null)
                        {
                            var minAgeDate = calculateDate(child.DOB, chkDose.MinAge).Date;
                            if (scheduleDTO.GivenDate!.Value.Date < minAgeDate)
                            {
                                var msg = (chkDose.Name ?? "A dose") + " cannot be given before " + minAgeDate.ToString("dd-MM-yyyy") + " (minimum age not reached).";
                                if (bulkIsNonDoctorActor)
                                    bulkErrors.Add(msg);
                                else if (!bulkErrors.Contains(msg))
                                    bulkErrors.Add("[Warning] " + msg);
                            }
                        }
                    }

                    // Dose.MaxAge — mirror single-give (PA = hard block, doctor = warning)
                    if (!scheduleDTO.IgnoreMaxAgeAtGiveTime && chkDose.MaxAge.HasValue)
                    {
                        var child = _db.Childs.FirstOrDefault(x => x.Id == chk.ChildId);
                        if (child != null)
                        {
                            var maxAgeDate = calculateDate(child.DOB, chkDose.MaxAge.Value).Date;
                            if (scheduleDTO.GivenDate!.Value.Date > maxAgeDate)
                            {
                                var msg = (chkDose.Name ?? "A dose") + " cannot be given after " + maxAgeDate.ToString("dd-MM-yyyy") + " (maximum age exceeded).";
                                if (bulkIsNonDoctorActor)
                                    bulkErrors.Add(msg);
                                else if (!bulkErrors.Contains("[Warning] " + msg))
                                    bulkErrors.Add("[Warning] " + msg);
                            }
                        }
                    }

                    // Brand.MinAge — mirror single-give (unconditional hard block for all actors,
                    // no override flag). Resolve this dose's chosen brand from ScheduleBrands
                    // (per-dose in a bulk give), falling back to the top-level BrandId.
                    var chkBrandId = scheduleDTO.ScheduleBrands
                        .Where(x => x.ScheduleId == chk.Id)
                        .Select(x => x.BrandId)
                        .FirstOrDefault() ?? scheduleDTO.BrandId;
                    if (chkBrandId.HasValue && chkBrandId.Value > 0)
                    {
                        var chkBrand = _db.Brands.FirstOrDefault(b => b.Id == chkBrandId.Value);
                        if (chkBrand != null && chkBrand.MinAge.HasValue)
                        {
                            var child = _db.Childs.FirstOrDefault(x => x.Id == chk.ChildId);
                            if (child != null)
                            {
                                var brandMinAgeDate = calculateDate(child.DOB, chkBrand.MinAge.Value).Date;
                                if (scheduleDTO.GivenDate!.Value.Date < brandMinAgeDate)
                                {
                                    var msg = chkBrand.Name + " cannot be given before " + brandMinAgeDate.ToString("dd-MM-yyyy") + ".";
                                    if (!bulkErrors.Contains(msg))
                                        bulkErrors.Add(msg);   // no [Warning] prefix → hard block for everyone
                                }
                            }
                        }
                    }

                    // MinGap
                    if (!scheduleDTO.IgnoreMinGapAtGiveTime && (chkDose.DoseOrder ?? 0) > 1 && chkDose.MinGap.HasValue)
                    {
                        var prevDoseChk = _db.Doses
                            .FirstOrDefault(x => x.VaccineId == chkDose.VaccineId && x.DoseOrder == (chkDose.DoseOrder - 1));
                        if (prevDoseChk != null)
                        {
                            var prevSchedChk = _db.Schedules
                                .FirstOrDefault(x => x.ChildId == chk.ChildId && x.DoseId == prevDoseChk.Id);

                            bool bulkPredecessorGivenSameVaccine = prevSchedChk != null
                                && prevSchedChk.IsDone
                                && prevSchedChk.GivenDate.HasValue;

                            // DTaP combo coverage — see the single-give path above for the full
                            // rationale. chkDose is loaded without the Vaccine nav, so read the flag
                            // directly rather than via chkDose.Vaccine.
                            var chkContainsDTaP = _db.Vaccines
                                .Where(v => v.Id == chkDose.VaccineId)
                                .Select(v => v.ContainsDTaP)
                                .FirstOrDefault();
                            bool bulkPredecessorCoveredByDTaP = !bulkPredecessorGivenSameVaccine
                                && chkContainsDTaP
                                && GetDTaPCoverageCount(_db, chk.ChildId) >= (chkDose.DoseOrder - 1);

                            // BUG-9 — previous dose must be recorded as given first, directly or via
                            // DTaP coverage (hard block, no override). Added plain (no [Warning]
                            // prefix) so it hard-blocks.
                            if (!bulkPredecessorGivenSameVaccine && !bulkPredecessorCoveredByDTaP)
                            {
                                var blockMsg = (chkDose.Name ?? "A dose") + " cannot be given until the previous dose of this vaccine is recorded as given.";
                                if (!bulkErrors.Contains(blockMsg))
                                    bulkErrors.Add(blockMsg);
                            }
                            else
                            {
                                DateTime bulkMinGapAnchor = bulkPredecessorGivenSameVaccine
                                    ? prevSchedChk!.GivenDate!.Value.Date
                                    : GetLastDTaPCoverageGivenDate(_db, chk.ChildId)!.Value.Date;
                                var minGapDate = calculateDate(bulkMinGapAnchor, chkDose.MinGap.Value).Date;
                                // CDC 4-day grace (MinGap only), unless the vaccine requires exact
                                // intervals (cholera/rabies). chkDose is loaded without the Vaccine
                                // nav, so read the flag directly.
                                var exactInterval = _db.Vaccines
                                    .Where(v => v.Id == chkDose.VaccineId)
                                    .Select(v => v.ExactIntervalRequired)
                                    .FirstOrDefault();
                                var enforcedGapDate = exactInterval ? minGapDate : minGapDate.AddDays(-CdcGraceDays);
                                if (scheduleDTO.GivenDate!.Value.Date < enforcedGapDate)
                                {
                                    var msg = (chkDose.Name ?? "A dose") + " cannot be given before " + minGapDate.ToString("dd-MM-yyyy") + " (minimum gap not met).";
                                    if (bulkIsNonDoctorActor)
                                        bulkErrors.Add(msg);
                                    else if (!bulkErrors.Contains("[Warning] " + msg))
                                        bulkErrors.Add("[Warning] " + msg);
                                }
                                else if (!exactInterval && scheduleDTO.GivenDate!.Value.Date < minGapDate)
                                {
                                    bulkGraceApplied = true;
                                    var gmsg = (chkDose.Name ?? "A dose") + " given " + (minGapDate - scheduleDTO.GivenDate!.Value.Date).Days
                                        + " day(s) early — valid under the CDC 4-day grace period.";
                                    if (!bulkGraceMessages.Contains(gmsg))
                                        bulkGraceMessages.Add(gmsg);
                                }
                            }
                        }
                    }
                }
                if (bulkErrors.Count > 0)
                {
                    // Any error NOT tagged [Warning] is a hard block: every PA error (added
                    // plain above) plus Brand.MinAge for any actor. If only [Warning] errors
                    // remain, the doctor gets a soft, overridable warning.
                    bool anyHardBlock = bulkErrors.Any(e => !e.StartsWith("[Warning]"));
                    // Strip the internal [Warning] marker from the user-facing text.
                    var combined = string.Join(" | ",
                        bulkErrors.Select(e => e.StartsWith("[Warning] ") ? e.Substring("[Warning] ".Length) : e));
                    if (anyHardBlock)
                        return new Response<ScheduleDTO>(false, combined, null);
                    else
                        return Response<ScheduleDTO>.Warning(combined);
                }
            }

            // Step 4b — unbatched-stock dry-run for bulk give (one aggregate confirmation, not a
            // popup per dose — this method is one request/one transaction, there's no round-trip
            // per item). Only checks doses that would actually consume stock (ResolveGiveDecision
            // .ConsumesStock == true) — a pre-period/OHF/historical dose never needed a batch, so
            // it's never flagged here. All schedules in dbChildSchedules share dbSchedule.Child
            // (same ChildId, same date), so clinic resolution is done once, not per item.
            if (scheduleDTO.IsDone == true && scheduleDTO.ConfirmUnbatchedGive == null)
            {
                var chkClinicId = ResolveClinicIdForStock(scheduleDTO.DoctorId, dbSchedule.Child?.ClinicId ?? 0, scheduleDTO.PaId);
                if (chkClinicId > 0 && IsInventoryEnabledForActor(scheduleDTO.DoctorId, chkClinicId))
                {
                    var chkPeriodStart = _db.Clinics
                        .Where(c => c.Id == chkClinicId).Select(c => c.StockPeriodStart).FirstOrDefault();

                    var unbatchedNames = new System.Collections.Generic.List<string>();
                    foreach (var chk in dbChildSchedules)
                    {
                        if (chk.IsDone == true) continue; // already given, not part of this transition
                        if (IsDiseaseSchedule(chk.Id)) continue; // no brand/stock for a disease row

                        var chkBrandId2 = scheduleDTO.ScheduleBrands
                            .Where(x => x.ScheduleId == chk.Id)
                            .Select(x => x.BrandId)
                            .FirstOrDefault() ?? scheduleDTO.BrandId;
                        if (!chkBrandId2.HasValue || chkBrandId2.Value <= 0) continue;

                        var chkDecision = InventoryTransactionService.ResolveGiveDecision(
                            chkBrandId2, scheduleDTO.GivenDate!.Value, chkPeriodStart, scheduleDTO.ReRecordHistorical);
                        if (!chkDecision.ConsumesStock) continue;

                        if (!_inventory.HasFillableBatch(chkBrandId2.Value, chkClinicId, scheduleDTO.GivenDate))
                        {
                            var chkBrandName = _db.Brands.Where(b => b.Id == chkBrandId2.Value).Select(b => b.Name).FirstOrDefault();
                            unbatchedNames.Add($"{chkBrandName} ({chk.Dose?.Name ?? chk.Dose?.Vaccine?.Name ?? "dose"})");
                        }
                    }
                    if (unbatchedNames.Count > 0)
                    {
                        return new Response<ScheduleDTO>(false,
                            $"{unbatchedNames.Count} of these {dbChildSchedules.Count} doses have no stock batch: {string.Join(", ", unbatchedNames)}. " +
                            "Cancel to add stock first, or resubmit to record them as unbatched.", null);
                    }
                }
            }

            // v2 date policy (§8): no give with a FUTURE date, on any path — reject the whole
            // bulk request before any dose is marked done. Only applies when actually giving, and
            // only when there's a real date to check — skipped for an all-disease batch, which
            // never sends one.
            if (scheduleDTO.IsDone && !allSelectedAreDisease && scheduleDTO.GivenDate!.Value.Date > Pkt.Today())
            {
                return new Response<ScheduleDTO>(false, "The given date cannot be in the future.", null);
            }

            // PA without "Back-date with brand": same rules as single give, checked for every dose
            // BEFORE any row is mutated (bulk sets the batch GivenDate on already-given rows too).
            if (scheduleDTO.IsDone && !allSelectedAreDisease && scheduleDTO.PaId.HasValue)
            {
                foreach (var chk in dbChildSchedules)
                {
                    var chkBrand = scheduleDTO.ScheduleBrands
                        .Where(x => x.ScheduleId == chk.Id)
                        .Select(x => x.BrandId)
                        .FirstOrDefault() ?? scheduleDTO.BrandId;
                    var chkErr = CheckBackdateBrandPermission(
                        scheduleDTO.PaId, true, IsDiseaseSchedule(chk.Id),
                        chk.IsDone == true, chk.GivenDate, chk.BrandId, chkBrand, scheduleDTO.GivenDate);
                    if (chkErr != null) return chkErr;
                }
            }

            // v2 §6.5a: on a bulk UNGIVE, pre-reset historical doses are left untouched and
            // reported — never silently un-recorded in a batch. (A PA can't ungive them at all;
            // even the doctor must undo them one at a time via single ungive with its warning.)
            int preResetSkipped = 0;

            foreach (var schedule in dbChildSchedules)
            {
                // Bulk ungive of a pre-reset given dose → skip this schedule entirely and count it.
                if (scheduleDTO.IsDone == false && schedule.IsDone == true && IsPreResetDose(schedule))
                {
                    preResetSkipped++;
                    continue;
                }

                var wasIsDone = schedule.IsDone;
                if (wasIsDone && scheduleDTO.IsDone == false && schedule.GivenDate.HasValue)
                    bulkUngiven.Add((schedule, schedule.GivenDate.Value));
                if (wasIsDone != scheduleDTO.IsDone)
                    bulkChanged.Add(schedule);
                var scheduleIsDisease = scheduleDTO.IsDone && IsDiseaseSchedule(schedule.Id);
                schedule.Weight =(scheduleDTO.Weight > 0) ? scheduleDTO.Weight : schedule.Weight;
                schedule.Height =(scheduleDTO.Height > 0) ? scheduleDTO.Height : schedule.Height;
                schedule.Circle =(scheduleDTO.Circle > 0) ? scheduleDTO.Circle : schedule.Circle;
                schedule.IsDone = scheduleDTO.IsDone;
                // A disease row carries no given date — same as the single-give endpoint. Every
                // other (real) row in the batch still gets the batch's one shared GivenDate.
                schedule.GivenDate = scheduleDTO.IsDone && !scheduleIsDisease
                    ? scheduleDTO.GivenDate!.Value.Date : (DateTime?)null;
                schedule.DoneAt = scheduleDTO.IsDone ? DateTime.UtcNow : (DateTime?)null;
                if (scheduleIsDisease)
                {
                    var scheduleBrandForDisease = scheduleDTO.ScheduleBrands.Find(x => x.ScheduleId == schedule.Id);
                    schedule.IsDisease = true;
                    schedule.DiseaseYear = scheduleBrandForDisease?.DiseaseYear ?? "";
                }
                if (scheduleDTO.PaymentMode != null) schedule.PaymentMode = scheduleDTO.PaymentMode;
                schedule.OnlineService = scheduleDTO.OnlineService;
                schedule.IsPaymentApproved = false;
                schedule.IsPAApprove= scheduleDTO.IsPAApprove;
                // Track which PA/Manager gave/ungave this dose; the PA is still the payment
                // collector even when a Manager gave it (see Schedule.GivenByManagerId comment —
                // Manager attribution is display-only, never a cash-math key).
                if (scheduleDTO.IsDone)
                {
                    schedule.GivenByPaId = scheduleDTO.PaId;
                    schedule.GivenByManagerId = scheduleDTO.ManagerId;
                    schedule.PaymentCollectorPaId = scheduleDTO.PaId.HasValue
                        ? scheduleDTO.PaId
                        : GetActivePaIdForChild(schedule.ChildId, schedule.Id);
                }
                else
                {
                    schedule.GivenByPaId = null;
                    schedule.GivenByManagerId = null;
                    schedule.PaymentCollectorPaId = null;
                    schedule.Amount = null;
                    // NOTE: InvoiceSubmissionId is intentionally NOT cleared here — the
                    // log/delete block just below still needs to read it (both to embed the FK
                    // into the PA-path log's Notes, and to look up the row for the doctor-path
                    // delete). It's cleared right after that block runs instead.
                }

                // PA/Manager audit counters
                if (scheduleDTO.PaId.HasValue || scheduleDTO.ManagerId.HasValue)
                {
                    if (scheduleDTO.IsDone == true && wasIsDone == false)
                        schedule.GiveCount++;
                    else if (scheduleDTO.IsDone == false && wasIsDone == true)
                        schedule.UngiveCount++;
                }

                // Same doctor/PA split as the single-dose Update() path above: the dose/stock
                // reversal still happens instantly for either actor. Doctor ungive deletes the
                // invoice immediately (no approval — a doctor approving their own action to
                // themselves would be circular). PA ungive does NOT touch the invoice inline —
                // it logs a pending reversal onto the doctor's existing "Pending Reversal
                // Approvals" queue (Payment Reconciliation page), same as the single-dose path.
                // Replaces the previous date-window-guess InvoiceAmendment logic that used to
                // live here (matched by InvoiceDate ± 1 day) — the same "guess instead of using
                // the FK" pattern this codebase has already been burned by more than once.
                if (scheduleDTO.IsDone == false && wasIsDone == true
                    && (schedule.InvoiceSubmissionId.HasValue || schedule.IsPaymentCollected))
                {
                    if (scheduleDTO.PaId.HasValue || scheduleDTO.ManagerId.HasValue)
                    {
                        // Manager ungive after payment shares PA's path — logged as a pending
                        // reversal for the doctor to approve, NOT deleted immediately like the
                        // doctor-initiated branch below. A Manager approving their own action to
                        // themselves would be exactly the circularity that branch exists to avoid
                        // for doctors, and final cash confirmation must stay doctor-only regardless.
                        _db.PaActivityLogs.Add(new PaActivityLog
                        {
                            PaId = scheduleDTO.PaId,
                            ManagerId = scheduleDTO.ManagerId,
                            DoctorId = VaccineAPI.Services.PaDoctor.Resolve(_db, scheduleDTO.PaId, scheduleDTO.ManagerId, scheduleDTO.DoctorId),
                            ClinicId = null,
                            PatientId = schedule.ChildId,
                            ActionCode = "UngiveAfterPayment",
                            Description = $"{(schedule.Dose?.Name ?? schedule.Dose?.Vaccine?.Name ?? $"Dose {schedule.DoseId}")} ungiven after invoicing for patient {schedule.ChildId}",
                            Notes = scheduleDTO.ManagerId.HasValue
                                ? $"Ungiven by Manager (Id {scheduleDTO.ManagerId}). Amount pending reversal: {schedule.Amount ?? 0} | ScheduleId: {schedule.Id} | InvoiceSubmissionId: {schedule.InvoiceSubmissionId}"
                                : $"Amount pending reversal: {schedule.Amount ?? 0} | ScheduleId: {schedule.Id} | InvoiceSubmissionId: {schedule.InvoiceSubmissionId}",
                            IsReversal = true,
                            ActionDate = DateTime.UtcNow
                        });
                    }
                    else if (schedule.InvoiceSubmissionId.HasValue)
                    {
                        var invoiceToDelete2 = _db.InvoiceSubmissions
                            .FirstOrDefault(i => i.Id == schedule.InvoiceSubmissionId.Value);
                        if (invoiceToDelete2 != null)
                        {
                            var amendmentsToDelete2 = _db.InvoiceAmendments
                                .Where(am => am.InvoiceSubmissionId == invoiceToDelete2.Id);
                            _db.InvoiceAmendments.RemoveRange(amendmentsToDelete2);

                            foreach (var linkedAssignment2 in _db.PAAssignments
                                .Where(a => a.InvoiceSubmissionId == invoiceToDelete2.Id).ToList())
                                linkedAssignment2.InvoiceSubmissionId = null;

                            _db.InvoiceSubmissions.Remove(invoiceToDelete2);
                        }
                    }
                    // Cleared after the block above, not before — the PA-path log needed to read
                    // it into Notes, and the doctor-path delete needed it to find the row.
                    schedule.InvoiceSubmissionId = null;
                }

                // Void the Invoice row immediately on ungive so the QR code on any downloaded PDF
                // shows "INVOICE CANCELLED" rather than the original valid invoice.
                if (scheduleDTO.IsDone == false && wasIsDone == true)
                {
                    var invoiceToVoid = _db.Invoices
                        .FirstOrDefault(i => i.DoseId == schedule.DoseId
                                          && i.ChildId == schedule.ChildId
                                          && i.DoctorId == scheduleDTO.DoctorId
                                          && i.IsVoided == false);
                    if (invoiceToVoid != null)
                    {
                        invoiceToVoid.IsVoided = true;
                        invoiceToVoid.SupersededBy = "UNGIVEN";
                        _db.Entry(invoiceToVoid).State = EntityState.Modified;
                    }
                }

                bool bulkBrandEntryHandled = false;
                if (scheduleDTO.ScheduleBrands.Count > 0)
                {
                    var scheduleBrand = scheduleDTO.ScheduleBrands.Find(
                        x => x.ScheduleId == schedule.Id
                    );
                    if (scheduleBrand != null)
                    {
                        bulkBrandEntryHandled = true;
                        if (scheduleBrand.Validity.HasValue)
                            schedule.Validity = scheduleBrand.Validity;

                        var previousBrandId = schedule.BrandId;
                        schedule.BrandId = scheduleBrand.BrandId;
                        // Site: nurse-chosen per dose (not derived from Brand like Route). Validated
                        // against the brand's route — forced-single routes coerce, invalid ones drop.
                        schedule.Site = NormalizeSiteForRoute(BrandRoute(scheduleBrand.BrandId), scheduleBrand.Site);

                        var bulkStockClinicId = ResolveClinicIdForStock(
                            scheduleDTO.DoctorId,
                            schedule.Child?.ClinicId ?? 0,
                            scheduleDTO.PaId
                        );

                        // v2: the batch this dose consumed (for Schedule.StockId + certificate lot).
                        int? bulkConsumedStockId = null;
                        bool bulkBlankIfNoBatch = false;

                        // v2: the old `GivenDate.Date == today` gate is REMOVED. The deduct/don't
                        // decision is now the §6.2a model, uniform with single give. Backdated,
                        // in-period, brand gives deduct unless the operator chose "just recording".

                        // v2 true→true brand-correction fix (bulk mirror of the single-give fix
                        // above): a dose already given, resubmitted still-given but with a
                        // DIFFERENT brand, used to fall through both transition blocks below (which
                        // only fire on false→true / true→false) with zero stock re-evaluation. The
                        // old brand's deduction was never reversed and the new brand was never
                        // deducted — permanent, silent drift. Reverse the old brand here exactly
                        // like a real ungive, then let the "give transition" block below run against
                        // the NEW scheduleBrand.BrandId by treating this row as not-yet-given.
                        if (wasIsDone == true && scheduleDTO.IsDone == true && previousBrandId.HasValue
                            && previousBrandId != scheduleBrand.BrandId)
                        {
                            var brandChangeClinicId = ResolveClinicIdForUngive(dbSchedule, scheduleDTO.DoctorId,
                                dbSchedule.Child != null ? dbSchedule.Child.ClinicId : 0, scheduleDTO.PaId);

                            if (brandChangeClinicId > 0 && IsInventoryEnabledForActor(scheduleDTO.DoctorId, brandChangeClinicId))
                            {
                                var brandChangeDoctorId = _db.Clinics
                                    .Where(c => c.Id == brandChangeClinicId)
                                    .Select(c => c.DoctorId)
                                    .FirstOrDefault();

                                if (brandChangeDoctorId <= 0)
                                {
                                    return new Response<ScheduleDTO>(false,
                                        $"Unable to resolve inventory owner doctor for rollback clinic {brandChangeClinicId} (schedule {schedule.Id}).", null);
                                }

                                var brandChangeInventory = _db.BrandAmounts
                                    .Where(b => b.BrandId == previousBrandId
                                             && b.DoctorId == brandChangeDoctorId
                                             && b.ClinicId == brandChangeClinicId)
                                    .FirstOrDefault();

                                if (brandChangeInventory == null)
                                {
                                    return new Response<ScheduleDTO>(false,
                                        $"Inventory row not found for brand {previousBrandId} at clinic {brandChangeClinicId} (schedule {schedule.Id}).", null);
                                }

                                var brandChangeEventDate = scheduleDTO.GivenDate ?? schedule.GivenDate ?? DateTime.UtcNow;
                                _inventory.UnadministerBulkSync(brandChangeInventory, brandChangeClinicId,
                                    previousBrandId.Value, schedule.Id, brandChangeEventDate, scheduleDTO.PaId);
                            }

                            wasIsDone = false;
                        }

                        // Ungive transition: dose was given before, now being ungiven. Restore
                        // inventory for whatever brand was actually deducted (previousBrandId).
                        //
                        // Uses ResolveClinicIdForUngive (the SAME resolver the single-give path
                        // uses), not ResolveClinicIdForStock — the latter answers "what clinic is
                        // this actor currently working from," which is right for a GIVE but wrong
                        // for an UNGIVE: if the actor's online-clinic assignment changed since the
                        // original give, it silently points the BrandAmount lookup below at the
                        // wrong clinic. ResolveClinicIdForUngive instead prefers matching the real
                        // Stock batch (brand+lot+expiry) the give actually consumed. A missed
                        // lookup here used to just skip the restore silently while schedule.IsDone
                        // was still flipped above as if the ungive fully happened — this is now a
                        // hard failure instead, matching the single-give/ungive path's own contract.
                        if (wasIsDone == true && scheduleDTO.IsDone == false && previousBrandId.HasValue)
                        {
                            var bulkUngiveErr = BulkUngiveRestore(schedule, scheduleDTO, previousBrandId.Value);
                            if (bulkUngiveErr != null) return bulkUngiveErr;
                        }

                        // Give transition: dose was not given before, now being given.
                        if (wasIsDone == false && scheduleDTO.IsDone == true
                            && scheduleBrand.BrandId.HasValue && scheduleBrand.BrandId.Value > 0)
                        {
                            var onlineClinicId = ResolveClinicIdForStock(
                                scheduleDTO.DoctorId,
                                schedule.Child?.ClinicId ?? 0,
                                scheduleDTO.PaId
                            );

                            if (onlineClinicId <= 0)
                            {
                                return new Response<ScheduleDTO>(
                                    false,
                                    "Unable to resolve online clinic for inventory consumption.",
                                    null
                                );
                            }

                            // v2 deduction-decision (§6.2a), uniform with single give.
                            var bulkPeriodStart = _db.Clinics
                                .Where(c => c.Id == onlineClinicId).Select(c => c.StockPeriodStart).FirstOrDefault();
                            var bulkDecision = InventoryTransactionService.ResolveGiveDecision(
                                scheduleBrand.BrandId, scheduleDTO.GivenDate!.Value, bulkPeriodStart, scheduleDTO.ReRecordHistorical);
                            if (bulkDecision.NeedsPrompt)
                            {
                                return new Response<ScheduleDTO>(false,
                                    "This dose is backdated. Choose whether it came from your stock before saving.", null);
                            }

                            var inventoryEnabled = IsInventoryEnabledForActor(scheduleDTO.DoctorId, onlineClinicId);
                            if (inventoryEnabled)
                            {
                                var inventoryDoctorId = _db.Clinics
                                    .Where(c => c.Id == onlineClinicId)
                                    .Select(c => c.DoctorId)
                                    .FirstOrDefault();

                                if (inventoryDoctorId <= 0)
                                {
                                    return new Response<ScheduleDTO>(
                                        false,
                                        $"Unable to resolve inventory owner doctor for clinic {onlineClinicId}.",
                                        null
                                    );
                                }

                                var brandInventory = _db.BrandAmounts
                                    .Where(
                                        b =>
                                            b.BrandId == scheduleBrand.BrandId.Value
                                            && b.DoctorId == inventoryDoctorId
                                            && b.ClinicId == onlineClinicId
                                    )
                                    .FirstOrDefault();

                                if (brandInventory == null)
                                {
                                    return new Response<ScheduleDTO>(
                                        false,
                                        BuildInventoryContextMessage(
                                            "Inventory row not found for brand",
                                            scheduleBrand.BrandId.Value,
                                            onlineClinicId
                                        ),
                                        null
                                    );
                                }

                                // v2: never hard-block on zero stock (§2.8 exception) — the give-at-zero
                                // path records, floors Count at 0, and flags NeedsReconcile.
                                // The picked batch must be the deducted batch — refuse the whole bulk rather than swap.
                                var bulkPickedBatchProblem = bulkDecision.ConsumesStock
                                    ? _inventory.PickedBatchProblem(scheduleBrand.BrandId.Value, onlineClinicId,
                                        scheduleBrand.Lot, scheduleBrand.Expiry, scheduleDTO.GivenDate!.Value)
                                    : null;
                                if (bulkPickedBatchProblem != null)
                                    return new Response<ScheduleDTO>(false, bulkPickedBatchProblem, null);

                                _inventory.AdministerSync(brandInventory, onlineClinicId, schedule.Id,
                                    scheduleDTO.GivenDate!.Value, scheduleDTO.PaId,
                                    bulkDecision.ConsumesStock, bulkDecision.Reason, out bulkConsumedStockId,
                                    scheduleBrand.Lot, scheduleBrand.Expiry);

                                schedule.StockId = bulkConsumedStockId;
                                bulkBlankIfNoBatch = bulkDecision.ConsumesStock;
                            }
                        }

                        // Stamp certificate lot/expiry: from the consumed batch, or blank at
                        // give-at-zero (no fabricated fallback, §6.3). Non-consuming gives keep
                        // the operator-typed lot from scheduleBrand.
                        ApplyStockSourceFields(schedule, scheduleBrand.BrandId, scheduleBrand.Lot,
                            scheduleBrand.Expiry, bulkStockClinicId, bulkConsumedStockId, bulkBlankIfNoBatch);
                    }
                }


                // Ungive with no brand entry for this dose in the request (a client may send none):
                // the stock must still come back, exactly as when brands are sent.
                if (!bulkBrandEntryHandled && wasIsDone == true && scheduleDTO.IsDone == false && schedule.BrandId.HasValue)
                {
                    var bulkUngiveErr2 = BulkUngiveRestore(schedule, scheduleDTO, schedule.BrandId.Value);
                    if (bulkUngiveErr2 != null) return bulkUngiveErr2;
                }

                // Only reschedule future doses for non-infinite vaccines. Skipped for a disease
                // row — there's no real GivenDate to re-anchor the vaccine's later doses off, and
                // the auto-skip below removes them from the pipeline entirely instead.
                if (!IsInfiniteDose(schedule.Dose) && !scheduleIsDisease)
                {
                    ChangeDueDatesOfInjectedSchedule(scheduleDTO, schedule, MinAgeFloor.PathBulkGive);
                }

                // Disease row: skip every OTHER dose of the same vaccine for this child, same as
                // the single-give endpoint (ScheduleController.Update) — a documented disease
                // means the remaining doses of that vaccine are never needed.
                if (scheduleIsDisease)
                {
                    var diseaseVaccineId = schedule.Dose?.VaccineId;
                    if (diseaseVaccineId.HasValue)
                    {
                        var siblingDoseIds = _db.Doses
                            .Where(x => x.VaccineId == diseaseVaccineId.Value && x.Id != schedule.DoseId)
                            .Select(x => x.Id)
                            .ToList();
                        if (siblingDoseIds.Count > 0)
                        {
                            var siblingSchedules = _db.Schedules
                                .Where(x => x.ChildId == schedule.ChildId && siblingDoseIds.Contains(x.DoseId))
                                .ToList();
                            foreach (var sibling in siblingSchedules)
                                sibling.IsSkip = true;
                        }
                    }
                }
            }
            // Step 6: take back the due-date push of every dose ungiven in this batch, earliest
            // dose first so a later dose in the batch is already reset when its turn comes.
            foreach (var u in bulkUngiven.OrderBy(x => x.Schedule.Dose?.DoseOrder ?? int.MaxValue))
                UndoDownstreamPushAfterUngive(u.Schedule, u.OldGiven);

            long bulkAuditAssignmentId = 0;
            // Auto-create assignment when PA bulk-gives vaccines with no prior open assignment,
            // and pin every dose actually given in this batch to it.
            if (scheduleDTO.IsDone && scheduleDTO.PaId.HasValue && scheduleDTO.DoctorId > 0)
            {
                // Give-side gate: money/stock-free doses get no assignment, pin or collector stamp.
                var ownedDoses = new List<Schedule>();
                foreach (var schedule in dbChildSchedules)
                {
                    if (!schedule.IsDone) continue;
                    if (bulkChanged.Contains(schedule) && GiveSkipsAssignment(schedule))
                        schedule.PaymentCollectorPaId = null;
                    else
                        ownedDoses.Add(schedule);
                }
                if (ownedDoses.Count > 0)
                {
                    bulkAuditAssignmentId = EnsurePAAssignment(dbSchedule.ChildId, scheduleDTO.PaId.Value, scheduleDTO.DoctorId, dbSchedule.Child != null ? (long?)dbSchedule.Child.ClinicId : null, ownedDoses[0]);
                    foreach (var schedule in ownedDoses)
                        LinkScheduleToAssignment(bulkAuditAssignmentId, schedule.Id);
                }
            }
            if (scheduleDTO.IsDone)
                foreach (var regiven in bulkChanged)
                    UngiveReversalGuard.RelinkOnRegive(_db, regiven);
            AuditGiveOrUngive(bulkChanged, scheduleDTO.IsDone, bulkAuditAssignmentId, scheduleDTO);
            // A doctor ungive that empties the PA's visit ends it like an approved refusal (spec §11).
            if (bulkUngiven.Count > 0 && AssignmentAudit.Actor(scheduleDTO.PaId, scheduleDTO.ManagerId, scheduleDTO.DoctorId).Type == "DOCTOR")
                VisitReversal.CloseEmptied(_db, bulkUngiven.Select(u => u.Schedule).ToList(), "Ungiven by the doctor");

            // Single transaction for the whole bulk batch (matches the existing single
            // SaveChanges()-for-everything semantics above) — a concurrent give/ungive on any
            // brand touched by this batch now fails the whole batch with a clear retry message
            // instead of silently racing past a stale Count/Quantity read.
            // Runs inside the request-wide transaction opened by Update() — committed or rolled back as one.
            try
            {
                _inventory.SaveAndAssert();
            }
            catch (DbUpdateConcurrencyException)
            {
                return new Response<ScheduleDTO>(false, "Inventory was updated by another action just now. Please retry.", null);
            }
            var bulkMsg = preResetSkipped > 0
                ? $"schedule updated successfully. {preResetSkipped} historical dose(s) from before the current stock period were left untouched — the doctor can undo them one at a time."
                : "schedule updated successfully.";
            return new Response<ScheduleDTO>(true, bulkMsg, null)
            {
                GraceApplied = bulkGraceApplied,
                GraceMessage = bulkGraceApplied ? string.Join(" ", bulkGraceMessages) : null
            };
        }

        [Owns(OwnerKind.Child, "ChildId")]
        [Owns(OwnerKind.Doctor, "DoctorId")]
        [HttpPut("update-bulk-invoice")]
        public Response<object> updateInvoice([FromBody] BulkInvoiceSubmitDTO dto)
        {
            // integrity.tx: the invoice, its dose links and the owner link used to commit in three separate saves, so a
            // failure in between left an invoice with money and no doses (71 such rows in prod). With the flag on they
            // commit together or not at all. Flag off = exactly the old behaviour.
            if (!FeatureFlags.IsOn(_db, "integrity.tx") || _db.Database.CurrentTransaction != null)
                return UpdateInvoiceCore(dto);
            using var tx = _db.Database.BeginTransaction();
            try
            {
                var result = UpdateInvoiceCore(dto);
                if (result.IsSuccess) tx.Commit(); else tx.Rollback();
                return result;
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }

        // Doctor only (INVOICE_FLOW_SPEC.md 4b). A new route, so a signed-in doctor is required even while the API is in Log mode.
        [Owns(OwnerKind.Child, "ChildId")]
        [Owns(OwnerKind.Doctor, "DoctorId")]
        [HttpPut("void-invoice")]
        public Response<object> VoidInvoice([FromBody] VoidInvoiceDTO dto)
        {
            var me = AuthContext.Current;
            if (me == null || me.Role != "DOCTOR" || me.DoctorId != dto.DoctorId)
                return new Response<object>(false, "Only the doctor can void an invoice. Sign in again if you are the doctor.", null);
            var why = InvoiceRules.Void(_db, dto.DoctorId, dto.ChildId, dto.ScheduleIds ?? new List<long>());
            if (why != null) return new Response<object>(false, why, null);
            _db.SaveChanges();
            return new Response<object>(true, "Invoice voided.", null);
        }

        private Response<object> UpdateInvoiceCore(BulkInvoiceSubmitDTO dto)
        {
            // Reject an InvoiceDate implausibly ahead of now — a real invoice was found live in
            // production 5 months in the future (InvoiceDate stamped from a due-date bucket the
            // client happened to be browsing instead of the actual given date; VacDoc's
            // resolveInvoiceDate() has since been hardened to block this client-side too, but this
            // guard closes the bug class server-side regardless of which client path sends it).
            // A far-PAST InvoiceDate is legitimate and expected — doctors routinely invoice
            // catch-up/backdated visits — so only the future direction is bounded, with a small
            // +2 day tolerance for UTC/PKT offset (PKT is UTC+5, so "today" in PKT can already be
            // tomorrow in UTC depending on time of day).
            if (dto.InvoiceDate.Date > DateTime.UtcNow.AddDays(2).Date)
                return new Response<object>(false, "Invoice date can't be in the future.", null);

            // ONE INVOICE = ONE VACCINE GROUP (same scheduled Date). The invoice for a re-download
            // or edit is the one the group's doses already reference. It is no longer matched by
            // child + InvoiceDate, which merged two groups given on the same day into a single
            // invoice (and so into one financial trail) — see PA_MULTI_ASSIGNMENT_SPEC.md I3.
            var dtoDoseIds = dto.Schedules.Select(x => x.Id).ToList();
            var dtoDoses = _db.Schedules.Where(x => dtoDoseIds.Contains(x.Id)).ToList();
            var referencedInvoiceIds = dtoDoses
                .Where(x => x.InvoiceSubmissionId.HasValue)
                .Select(x => x.InvoiceSubmissionId.Value)
                .Distinct()
                .OrderByDescending(x => x)
                .ToList();
            InvoiceSubmission? existing = null;
            foreach (var refId in referencedInvoiceIds)
            {
                var cand = _db.InvoiceSubmissions.FirstOrDefault(x => x.Id == refId && x.ChildId == dto.ChildId
                                                                      && x.InvoiceStatus != "Cancelled");
                if (cand != null) { existing = cand; break; }
            }
            if (existing == null && referencedInvoiceIds.Count == 0)
            {
                // Legacy invoices from before doses carried the invoice id: match by child + date
                // (±1 day for the UTC/PKT offset) but ONLY an invoice no dose references, so a
                // same-day invoice that belongs to another group is never picked up.
                var invoiceDateMin = dto.InvoiceDate.Date.AddDays(-1);
                var invoiceDateMax = dto.InvoiceDate.Date.AddDays(1);
                existing = _db.InvoiceSubmissions
                    .Where(x => x.ChildId == dto.ChildId && x.DoctorId == dto.DoctorId
                                && x.InvoiceDate.Date >= invoiceDateMin && x.InvoiceDate.Date <= invoiceDateMax
                                && x.InvoiceStatus != "Cancelled"
                                && !_db.Schedules.Any(sc => sc.InvoiceSubmissionId == x.Id))
                    .OrderByDescending(x => x.Id)
                    .FirstOrDefault();
            }
            InvoiceSubmission? invoiceForOwnerLink = null;   // linked to its assignment after the dose stamps are saved
            bool ownerLinkOverwritePa = true;
            bool ownerLinkCreatedNow = false;

            // If the existing row was ungiven (pending reversal approval), treat this download
            // as a fresh invoice for the re-given vaccines.
            if (existing != null && existing.InvoiceStatus == "UngiveReversal")
            {
                // Doctor re-downloading: auto-cancel the pending amendment so reconciliation queue stays clean.
                // PA re-downloading: leave amendment pending — doctor reviews PA actions later.
                if (!dto.PaId.HasValue)
                {
                    var pendingAmendment = _db.InvoiceAmendments
                        .FirstOrDefault(a => a.InvoiceSubmissionId == existing.Id
                                          && a.AmendmentType == "Ungive"
                                          && a.ApprovedAt == null
                                          && a.RejectedAt == null);
                    if (pendingAmendment != null)
                    {
                        pendingAmendment.ApprovedAt = DateTime.UtcNow;
                        pendingAmendment.Notes = (pendingAmendment.Notes ?? "") + " [Auto-cancelled: doctor re-downloaded]";
                    }
                    existing.InvoiceStatus = "Cancelled";
                    _db.Entry(existing).State = EntityState.Modified;
                }
                existing = null;
            }

            if (existing != null)
            {
                // PA-specific edit restrictions
                if (dto.PaId.HasValue)
                {
                    if (existing.EditCount >= 1)
                        return new Response<object>(false, "Invoice has already been edited once. Further changes are not allowed.", null);

                    var pktToday = Pkt.NowWall().Date;
                    if (existing.SubmittedAt.AddHours(Pkt.OffsetHours).Date != pktToday)
                        return new Response<object>(false, "Invoice can only be edited on the same day it was first submitted.", null);

                    if (existing.PaId != dto.PaId)
                        return new Response<object>(false, "Only the PA who submitted this invoice can edit it.", null);

                    var oldAmount = existing.TotalAmount;
                    var newAmount = dto.Schedules.Sum(s => s.Amount) + dto.ConsultationFee;

                    // Create an InvoiceAmendment to freeze Amount1 pending doctor approval.
                    // TotalAmount stays at Amount1 until the doctor acts — PA payable is unchanged.
                    _db.InvoiceAmendments.Add(new InvoiceAmendment
                    {
                        InvoiceSubmissionId = existing.Id,
                        AmendmentType = "Edit",
                        OldAmount = oldAmount,
                        NewAmount = newAmount,
                        PaId = dto.PaId.Value,
                        DoctorId = dto.DoctorId,
                        Notes = $"PA edited invoice. Consultation fee: {dto.ConsultationFee}",
                        NewConsultationFee = dto.ConsultationFee,
                        CreatedAt = DateTime.UtcNow
                    });

                    existing.EditCount++;
                    existing.HasPendingAmendment = true;
                    if (dto.ClinicId.HasValue && existing.ClinicId == null)
                        existing.ClinicId = dto.ClinicId;
                    _db.Entry(existing).State = EntityState.Modified;
                }
                else if (dto.ManagerId.HasValue)
                {
                    // Manager edit — shares PA's exact 1-edit-total cap and same-day window, but
                    // is NOT PA-ownership-scoped (a Manager isn't the invoice's submitter). Scoped
                    // by ManagerAccess clinic-fence instead, matching every other Manager permission.
                    var managerPerm = _db.ManagerPermissions.FirstOrDefault(p => p.ManagerId == dto.ManagerId.Value);
                    if (managerPerm == null || !managerPerm.CanEditInvoice)
                        return new Response<object>(false, "You do not have permission to edit invoices.", null);

                    var invoiceClinicId = dto.ClinicId ?? existing.ClinicId;
                    if (invoiceClinicId.HasValue)
                    {
                        var hasAccess = _db.ManagerAccess.Any(a => a.ManagerId == dto.ManagerId.Value && a.ClinicId == invoiceClinicId.Value);
                        if (!hasAccess)
                            return new Response<object>(false, "This invoice's clinic is outside your access.", null);
                    }

                    if (existing.EditCount >= 1)
                        return new Response<object>(false, "Invoice has already been edited once. Further changes are not allowed.", null);

                    var pktTodayMgr = Pkt.NowWall().Date;
                    if (existing.SubmittedAt.AddHours(Pkt.OffsetHours).Date != pktTodayMgr)
                        return new Response<object>(false, "Invoice can only be edited on the same day it was first submitted.", null);

                    var oldAmountMgr = existing.TotalAmount;
                    var newAmountMgr = dto.Schedules.Sum(s => s.Amount) + dto.ConsultationFee;

                    _db.InvoiceAmendments.Add(new InvoiceAmendment
                    {
                        InvoiceSubmissionId = existing.Id,
                        AmendmentType = "Edit",
                        OldAmount = oldAmountMgr,
                        NewAmount = newAmountMgr,
                        ManagerId = dto.ManagerId.Value,
                        DoctorId = dto.DoctorId,
                        Notes = $"Manager edited invoice. Consultation fee: {dto.ConsultationFee}",
                        NewConsultationFee = dto.ConsultationFee,
                        CreatedAt = DateTime.UtcNow
                    });

                    existing.EditCount++;
                    existing.EditedByManagerId = dto.ManagerId;
                    existing.HasPendingAmendment = true;
                    if (dto.ClinicId.HasValue && existing.ClinicId == null)
                        existing.ClinicId = dto.ClinicId;
                    _db.Entry(existing).State = EntityState.Modified;
                }
                else
                {
                    // Doctor editing — no 1-edit cap / same-day window (doctor is the final
                    // authority on their own invoices, unlike PA/Manager), but still recorded
                    // as an InvoiceAmendment for the same audit trail the reconciliation page
                    // shows for PA/Manager edits. Auto-approved in the same call since the
                    // doctor is both editor and approver — TotalAmount applies immediately,
                    // no separate approval click, no HasPendingAmendment window.
                    var oldAmountDoc = existing.TotalAmount;
                    var newAmount = dto.Schedules.Sum(s => s.Amount) + dto.ConsultationFee;

                    var now = DateTime.UtcNow;
                    _db.InvoiceAmendments.Add(new InvoiceAmendment
                    {
                        InvoiceSubmissionId = existing.Id,
                        AmendmentType = "Edit",
                        OldAmount = oldAmountDoc,
                        NewAmount = newAmount,
                        DoctorId = dto.DoctorId,
                        Notes = $"Doctor edited invoice. Consultation fee: {dto.ConsultationFee}",
                        NewConsultationFee = dto.ConsultationFee,
                        CreatedAt = now,
                        IsApprovedByDoctor = true,
                        ApprovedAt = now,
                        ApprovedByDoctorId = dto.DoctorId
                    });

                    existing.ConsultationFee = dto.ConsultationFee;
                    existing.TotalAmount = newAmount;
                    existing.EditCount++;
                    if (dto.ClinicId.HasValue && existing.ClinicId == null)
                        existing.ClinicId = dto.ClinicId;

                    // Self-heal PaId: if the doctor is editing and this invoice isn't linked
                    // to the currently active PA assignment, sync it. Covers cases where the
                    // one-shot stamp in PAAssignmentController.Create missed this invoice
                    // (wrong ordering, no matching PaId==null row at assignment time, etc.).
                    invoiceForOwnerLink = existing;

                    _db.Entry(existing).State = EntityState.Modified;
                }
            }
            else
            {
                // One invoice = one vaccine group: doses from different groups (different scheduled
                // Dates) can never share a new invoice. Download each group separately.
                if (dtoDoses.Select(x => x.Date.Date).Distinct().Count() > 1)
                    return new Response<object>(false,
                        "One invoice can cover only one vaccine group. Download a separate invoice for each group.", null);

                // Charge fee by a PA or manager: only for doses given today (INVOICE_FLOW_SPEC.md 4a).
                if (InvoiceRules.StaffFeeBlocked(dtoDoses, dto.PaId, dto.ManagerId, Pkt.Today()))
                    return new Response<object>(false, InvoiceRules.FeePastDateMsg, null);

                // First download — only carry over PaymentMode if the PA has actually recorded
                // payment for one of these schedules. Schedule.PaymentMode defaults to "Cash"
                // even when no payment has been collected, so gate on IsPaymentCollected to
                // avoid the reconciliation table showing "Cash" before the PA picks a mode.
                var scheduleIds = dto.Schedules.Select(s => s.Id).ToList();
                var paymentMode = _db.Schedules
                    .Where(s => scheduleIds.Contains(s.Id) && s.IsPaymentCollected && s.PaymentMode != null)
                    .Select(s => s.PaymentMode)
                    .FirstOrDefault();

                var newTotal = dto.Schedules.Sum(s => s.Amount) + dto.ConsultationFee;
                var newInvoice = new InvoiceSubmission
                {
                    ChildId = dto.ChildId,
                    DoctorId = dto.DoctorId,
                    PaId = dto.PaId,
                    ClinicId = dto.ClinicId,
                    InvoiceDate = dto.InvoiceDate.Date,
                    SubmittedAt = DateTime.UtcNow,
                    ConsultationFee = dto.ConsultationFee,
                    TotalAmount = newTotal,
                    EditCount = 0,
                    InvoiceStatus = "Active",
                    PaymentMode = paymentMode
                };

                _db.InvoiceSubmissions.Add(newInvoice);
                _db.SaveChanges(); // need newInvoice.Id before linking it to the assignment below

                // Link this invoice to the child's active assignment's InvoiceSubmissionId FK —
                // whether the doctor downloaded it (PaId stamped here too) or the PA submitted
                // it themselves (PaId already set via dto.PaId — never overwritten, just linked).
                invoiceForOwnerLink = newInvoice;
                ownerLinkOverwritePa = !dto.PaId.HasValue;
                ownerLinkCreatedNow = true;
            }

            // The invoice this submission is (existing, being edited) or just became (newInvoice).
            // PA/Manager edits of an existing invoice also re-stamp their doses, but never overwrite
            // the invoice's PA.
            if (invoiceForOwnerLink == null && existing != null)
            {
                invoiceForOwnerLink = existing;
                ownerLinkOverwritePa = false;
            }
            var invoiceSubmissionId = invoiceForOwnerLink != null ? invoiceForOwnerLink.Id : 0;

            foreach (var item in dto.Schedules)
            {
                var schedulec = dtoDoses.FirstOrDefault(x => x.Id == item.Id);
                if (schedulec != null)
                {
                    schedulec.Amount = item.Amount;
                    // Stamp the direct link every download/edit — this is the source of truth for
                    // "is this dose invoiced" from here on, not a date match against InvoiceDate.
                    if (invoiceSubmissionId != 0)
                        schedulec.InvoiceSubmissionId = invoiceSubmissionId;
                }
            }

            // Doses carry the invoice id now: save, then let the assignment that owns this
            // invoice's group (resolved through its pins) take the invoice, pins and collector.
            _db.SaveChanges();
            if (invoiceForOwnerLink != null)
                SyncInvoicePaToActiveAssignment(invoiceForOwnerLink, dto.ChildId, ownerLinkOverwritePa, ownerLinkCreatedNow,
                    AssignmentAudit.Actor(dto.PaId, dto.ManagerId, dto.DoctorId));

            _db.SaveChanges();
            return new Response<object>(true, "Invoice updated successfully.", null);
        }

        // Links an InvoiceSubmission to whatever PA is currently actively assigned to this
        // child (there is at most one — PAAssignmentController.Create blocks a second active
        // assignment per child), and stamps the assignment's InvoiceSubmissionId FK directly.
        // No date/PA guessing: "the active assignment for this child" is already a unique,
        // enforced fact, so this is a direct lookup-and-link, not an inference.
        // Used by update-bulk-invoice's doctor-driven branches to self-heal invoices that
        // PAAssignmentController.Create's one-shot stamp missed (e.g. assign-then-download
        // ordering). Caller must SaveChanges() after calling this if invoice.Id was just assigned.
        // allowPaIdOverwrite should be false when a specific PA explicitly submitted this
        // invoice themselves (dto.PaId.HasValue) — their own stamp must never be overwritten,
        // even if a different PA is now the active assignment (e.g. reassigned afterward).
        // PA to stamp as collector / gate a Manager give. With a scheduleId the owner is resolved
        // through the dose's own pin (never "the child's newest open assignment"); without one it
        // only answers "does the child have any open assignment" (Manager gate).
        private long? GetActivePaIdForChild(long childId, long? scheduleId = null)
        {
            if (scheduleId.HasValue)
                return AssignmentResolver.OwnerPaIdForDose(_db, childId, scheduleId.Value);
            return AssignmentResolver.OpenForChild(_db, childId)
                .OrderByDescending(a => a.AssignedAt)
                .Select(a => (long?)a.PersonalAssistantId)
                .FirstOrDefault();
        }

        // Links an invoice to the assignment that OWNS its vaccine group. The owner is resolved
        // through the pin table (the open assignment pinning a dose of this group), never "the
        // child's newest open assignment". invoiceCreatedThisRequest: the invoice was just created
        // by this download, so all its doses are the visit by definition. For a pre-existing
        // invoice (re-download/edit) a doctor-confirmed invoice is never re-attributed and
        // PaVisitGuard filters which doses may be pinned/stamped.
        private void SyncInvoicePaToActiveAssignment(InvoiceSubmission invoice, long childId, bool allowPaIdOverwrite = true, bool invoiceCreatedThisRequest = false, (string Type, long Id)? auditActor = null)
        {
            if (invoice.Id <= 0)
                return;
            if (!invoiceCreatedThisRequest && invoice.IsConfirmedByDoctor)
                return;
            if (invoiceCreatedThisRequest)
                FinancialAudit.Stamp(_db, "InvoiceCreate", doctorId: invoice.DoctorId, clinicId: invoice.ClinicId, childId: childId,
                    invoiceSubmissionId: invoice.Id, amount: invoice.TotalAmount, claimedPaId: auditActor?.Type == "PA" ? auditActor?.Id : null,
                    detail: new { invoicePaIdAtCreate = invoice.PaId });

            var invoiceDoses = _db.Schedules
                .Where(s => s.ChildId == childId && s.InvoiceSubmissionId == invoice.Id)
                .ToList();
            if (invoiceDoses.Count == 0)
                return;

            var owners = AssignmentResolver.OpenOwnersOfDoses(_db, childId, invoiceDoses);
            PAAssignment? owner = null;
            if (owners.Count == 1)
                owner = owners[0];
            else if (owners.Count > 1 && owners.Select(o => o.PersonalAssistantId).Distinct().Count() == 1)
                owner = owners[0];            // legacy duplicate rows of the same PA: newest, no cross-PA guess
            // Point C (HISTORICAL_ENTRY_PA_OWNERSHIP_SPEC.md): money-free gives skip assignment at give
            // time, so when an invoice later covers them the PA who gave them becomes responsible.
            // Only when NO assignment covers any dose (owners.Count == 0), never for an ambiguous group.
            var pointCPaId = (long?)null;
            if (owner == null && owners.Count == 0)
            {
                owner = AdoptGivingPaForInvoicedDoses(invoice, childId, invoiceDoses);
                if (owner != null) pointCPaId = owner.PersonalAssistantId;
            }
            if (owner == null)
                return;                       // no assignment covers this group (or ambiguous): leave it alone

            IEnumerable<Schedule> toLink = invoiceDoses;
            if (pointCPaId.HasValue)
                toLink = invoiceDoses.Where(s => s.GivenByPaId == pointCPaId);   // only what this PA gave
            else if (!invoiceCreatedThisRequest)
                toLink = invoiceDoses.Where(s => VaccineAPI.Services.PaVisitGuard.DoseBelongsToVisit(
                    s, invoice, owner.AssignedAt, owner.PersonalAssistantId));
            var linkList = toLink.ToList();
            if (linkList.Count == 0 && !invoiceCreatedThisRequest)
                return;                       // nothing on this invoice belongs to the visit

            if (allowPaIdOverwrite && invoice.PaId != owner.PersonalAssistantId)
            {
                var pa = _db.PersonalAssistant.Find(owner.PersonalAssistantId);
                var paName = pa?.Name ?? "PA";
                invoice.PaId = owner.PersonalAssistantId;
                // Label from THIS invoice's own doses (not every un-invoiced dose of the child).
                invoice.SubmittedByLabel = (invoiceDoses.Any(x => x.GivenByManagerId.HasValue) ? "Manager/(" : "Doctor/(") + paName + ")";
            }

            // The assignment's single invoice link is only a hint: set it when empty or when it
            // points at a cancelled invoice (re-download); never overwrite a live different invoice.
            var currentFk = owner.InvoiceSubmissionId.HasValue
                ? _db.InvoiceSubmissions.Find(owner.InvoiceSubmissionId.Value) : null;
            if (owner.InvoiceSubmissionId != invoice.Id
                && (currentFk == null || currentFk.InvoiceStatus == "Cancelled"))
            {
                owner.InvoiceSubmissionId = invoice.Id;
                _db.Entry(owner).State = EntityState.Modified;
            }

            foreach (var s in linkList)
            {
                // A dose already pinned by a DIFFERENT open assignment is not stolen.
                var current = AssignmentResolver.OpenAssignmentForDose(_db, s.Id);
                if (current != null && current.Id != owner.Id)
                    continue;
                LinkScheduleToAssignment(owner.Id, s.Id);
                if (s.PaymentCollectorPaId != owner.PersonalAssistantId)
                {
                    s.PaymentCollectorPaId = owner.PersonalAssistantId;
                    _db.Entry(s).State = EntityState.Modified;
                }
            }
            if ((invoiceCreatedThisRequest || pointCPaId.HasValue) && auditActor.HasValue)
                AssignmentAudit.Add(_db, "Invoiced", owner, auditActor.Value.Type,
                    auditActor.Value.Type == "DOCTOR" ? owner.DoctorId : auditActor.Value.Id,
                    "Invoice " + invoice.Id + " created, " + invoice.TotalAmount.ToString("0"),
                    null, new { invoiceId = invoice.Id, amount = invoice.TotalAmount });
            _db.SaveChanges();
        }

        // Point C. Invoiced doses that no open assignment covers and that one PA gave (GivenByPaId,
        // which is kept even when the give skipped assignment) hand that PA the liability: create or
        // reuse the assignment for the dose's group and return it. Null when nothing qualifies, when
        // the givers differ (no cross-PA guess), or when a manager/doctor gave (invoice stays unowned).
        private PAAssignment? AdoptGivingPaForInvoicedDoses(InvoiceSubmission invoice, long childId, List<Schedule> invoiceDoses)
        {
            var unowned = invoiceDoses
                .Where(s => s.IsDone && s.GivenByPaId.HasValue
                            && AssignmentResolver.OpenAssignmentForDose(_db, s.Id) == null)
                .ToList();
            if (unowned.Count == 0) return null;
            var paId = unowned[0].GivenByPaId!.Value;
            if (unowned.Any(s => s.GivenByPaId != paId)) return null;
            if (_db.PersonalAssistant.Find(paId) == null) return null;

            var clinicId = _db.Childs.Where(c => c.Id == childId).Select(c => (long?)c.ClinicId).FirstOrDefault();
            long firstId = 0;
            foreach (var dose in unowned)
            {
                var id = EnsurePAAssignment(childId, paId, invoice.DoctorId, clinicId, dose);
                if (id <= 0) continue;
                LinkScheduleToAssignment(id, dose.Id);
                _db.SaveChanges();   // so the next dose of the same group sees the pin
                if (firstId == 0) firstId = id;
            }
            return firstId > 0 ? _db.PAAssignments.Find(firstId) : null;
        }

        // Whether to stamp "Doctor/(PA Name)" or "Manager/(PA Name)" onto an invoice's
        // SubmittedByLabel — checks whether any of the child's given-but-not-yet-invoiced
        // doses were actually given by a Manager (GivenByManagerId set) rather than assuming
        // "Doctor" for every non-PA give. Defaults to "Doctor/(PA Name)" when no such dose is
        // found (the pre-existing behavior, unchanged for every actual doctor give).
        private string DetermineSubmittedByLabel(long childId, string paName)
        {
            bool givenByManager = _db.Schedules
                .Any(s => s.ChildId == childId && s.IsDone && s.GivenByManagerId.HasValue && s.InvoiceSubmissionId == null);
            return (givenByManager ? "Manager/(" : "Doctor/(") + paName + ")";
        }

        // The PA cash-payment system's confirmed real go-live date — earliest real PAAssignment
        // row in production, 2026-05-28. An InvoiceSubmission whose SubmittedAt predates this is
        // definitionally not a real payment-flow transaction: either the 2026-08-28 Historical
        // Backfill (SubmittedByLabel='Historical Backfill') or an earlier, separate batch that
        // stamped a per-PA label with the same synthetic midnight-exact SubmittedAt signature (see
        // the 2026-09-16 schedules_paymentcollected_precutoff_backup correction). Used to hide the
        // PAYMENT action button on old doses that were never meant to go through PA cash collection.
        private static readonly DateTime PaPaymentSystemLaunch = new DateTime(2026, 5, 28);

        [Owns(OwnerKind.Child, "childId")]
        [Owns(OwnerKind.Doctor, "doctorId")]
        [HttpGet("invoice-status")]
        public ActionResult GetInvoiceStatus([FromQuery] long childId, [FromQuery] long doctorId, [FromQuery] DateTime invoiceDate, [FromQuery] long? invoiceSubmissionId = null)
        {
            // Same ±1 day window as update-bulk-invoice's existing-row lookup, to guard
            // against the same UTC/PKT offset that can shift InvoiceDate by a day between calls.
            var invoiceDateMin = invoiceDate.Date.AddDays(-1);
            var invoiceDateMax = invoiceDate.Date.AddDays(1);
            // With the visit's own invoice id the answer is for that visit, not for the day (two visits can be given on one
            // day). A voided invoice never answers.
            var submission = invoiceSubmissionId > 0
                ? _db.InvoiceSubmissions.FirstOrDefault(x => x.Id == invoiceSubmissionId && x.ChildId == childId
                                                             && x.DoctorId == doctorId && x.InvoiceStatus != "Cancelled")
                : _db.InvoiceSubmissions.FirstOrDefault(x =>
                x.ChildId == childId &&
                x.DoctorId == doctorId &&
                x.InvoiceStatus != "Cancelled" &&
                x.InvoiceDate.Date >= invoiceDateMin &&
                x.InvoiceDate.Date <= invoiceDateMax);

            if (submission == null)
                return Ok(new { isSubmitted = false, editCount = 0, canEdit = true, submittedByPaId = (long?)null, isPrePaymentSystem = false });

            var pktNow = Pkt.NowWall();
            bool canEdit = submission.EditCount < 1 && submission.SubmittedAt.AddHours(Pkt.OffsetHours).Date == pktNow.Date;
            bool isPrePaymentSystem = submission.SubmittedAt < PaPaymentSystemLaunch;
            return Ok(new { isSubmitted = true, editCount = submission.EditCount, canEdit, submittedByPaId = submission.PaId, isPrePaymentSystem });
        }

        // Converts a GapInDays code into a human-readable duration for messages
        public static string DescribeGapInDays(int gapInDays)
        {
            if (gapInDays >= 401 && gapInDays <= 460)
                return Pluralize(gapInDays - 400, "month");
            else if (gapInDays == 4109)
                return Pluralize(109, "month");
            else if (gapInDays == 4110)
                return Pluralize(110, "month");
            else if (gapInDays == 4113)
                return Pluralize(113, "month");
            else if (gapInDays == 4114)
                return Pluralize(114, "month");
            else if (gapInDays == 4164)
                return Pluralize(164, "month");
            else if (gapInDays == 462)
                return Pluralize(62, "month");
            else if (gapInDays >= 3001 && gapInDays <= 3020)
                return Pluralize(gapInDays - 3000, "year");
            else if (gapInDays >= 7 && gapInDays % 7 == 0)
                return Pluralize(gapInDays / 7, "week");
            else
                return Pluralize(gapInDays, "day");
        }

        private static string Pluralize(int value, string unit)
        {
            return value + " " + unit + (value == 1 ? "" : "s");
        }

        // DTaP combo-coverage: how many DTaP-equivalent doses has this child already been
        // GIVEN, summed across every vaccine flagged Vaccine.ContainsDTaP (any mix of combo
        // and standalone). Shared by DoseController.GetSDosesForChild (Add Dose grey-out
        // display) and the give-time predecessor checks below (single-give + bulk-give) —
        // one implementation so the three call sites can't drift apart. Positional/flat
        // count only, per the confirmed design: not per-slot combo attribution.
        public static int GetDTaPCoverageCount(Context db, long childId)
        {
            return db.Schedules
                .Count(s => s.ChildId == childId
                    && s.IsDone
                    && s.Dose.Vaccine.ContainsDTaP);
        }

        // Distinct names of the ContainsDTaP vaccines that contributed to
        // GetDTaPCoverageCount for this child — used for the "Covered by X, Y" label.
        // Flat set, not tied to which specific slot came from which vaccine.
        public static List<string> GetDTaPCoverageSourceNames(Context db, long childId)
        {
            return db.Schedules
                .Where(s => s.ChildId == childId
                    && s.IsDone
                    && s.Dose.Vaccine.ContainsDTaP)
                .Select(s => s.Dose.Vaccine.Name)
                .Distinct()
                .ToList();
        }

        // Most recent GivenDate among this child's given DTaP-equivalent doses (across all
        // ContainsDTaP vaccines). Used to anchor the MinGap floor when a standalone dose's
        // "previous dose" was never given directly but is covered by combo doses instead —
        // there is no same-vaccine predecessor Schedule.GivenDate to anchor off in that case.
        public static DateTime? GetLastDTaPCoverageGivenDate(Context db, long childId)
        {
            return db.Schedules
                .Where(s => s.ChildId == childId
                    && s.IsDone
                    && s.Dose.Vaccine.ContainsDTaP
                    && s.GivenDate.HasValue)
                .OrderByDescending(s => s.GivenDate)
                .Select(s => (DateTime?)s.GivenDate)
                .FirstOrDefault();
        }

        //date Function
        public static DateTime calculateDate(DateTime date, int GapInDays)
        {
            // Months: codes 401-460 = 1-60 months
            if (GapInDays >= 401 && GapInDays <= 460)
                return date.AddMonths(GapInDays - 400);
            // Extended months: 4109, 4110, 4113, 4114
            else if (GapInDays == 4109)
                return date.AddMonths(109);
            else if (GapInDays == 4110)
                return date.AddMonths(110);
            else if (GapInDays == 4113)
                return date.AddMonths(113);
            else if (GapInDays == 4114)
                return date.AddMonths(114);
            else if (GapInDays == 4164)
                return date.AddMonths(164);
            else if (GapInDays == 462)
                return date.AddMonths(62);
            // Years: codes 3001-3020 = 1-20 years
            else if (GapInDays >= 3001 && GapInDays <= 3020)
                return date.AddYears(GapInDays - 3000);
            // Composite: 3101 = 1 Year + 2 Weeks (exact across leap years)
            else if (GapInDays == 3101)
                return date.AddYears(1).AddDays(14);
            // Days and weeks: raw AddDays
            else
                return date.AddDays(GapInDays);
        }

        // CDC 4-day grace period: a dose given up to 4 days before its minimum INTERVAL
        // (MinGap) still counts as valid. Applies to MinGap only (not MinAge/MaxAge), and
        // never to vaccines flagged ExactIntervalRequired (cholera/rabies). Same day-count
        // convention as calculateDate (day-of-dose = day 0), so we just subtract days.
        internal const int CdcGraceDays = 4;
        private const string CdcGraceUrl = "https://www.cdc.gov/vaccines/hcp/imz-best-practices/timing-spacing-immunobiologics.html";

        // Maps a reschedule rejection message (from ChangeDueDatesOfSchedule, which returns a
        // human-worded string) to a stable code the client branches on. This keeps the last bit
        // of prose-parsing on the server, where the wording is defined — the client no longer
        // has to string-match the message (which silently broke when the casing/wording drifted).
        // Codes: MAX_AGE, MIN_AGE_FROM_DOB, MIN_GAP_FROM_PREV, BEFORE_PREV_DOSE (no override).
        private static string? RuleCodeForRescheduleMessage(string message)
        {
            if (string.IsNullOrEmpty(message)) return null;
            if (message.Contains("greater than the Max Age of dose"))
                return "MAX_AGE";
            if (message.Contains("minimum age of this vaccine from date of birth should be"))
                return "MIN_AGE_FROM_DOB";
            if (message.Contains("minimum gap from the previous dose of this vaccine should be"))
                return "MIN_GAP_FROM_PREV";
            if (message.Contains("before or on the same date as the previous dose"))
                return "BEFORE_PREV_DOSE";
            return null;
        }

        private string BuildInventoryContextMessage(string prefix, long? brandId, long clinicId)
        {
            var brandName = _db.Brands
                .Where(b => b.Id == (brandId ?? 0))
                .Select(b => b.Name)
                .FirstOrDefault();

            var clinicName = _db.Clinics
                .Where(c => c.Id == clinicId)
                .Select(c => c.Name)
                .FirstOrDefault();

            var safeBrandName = string.IsNullOrWhiteSpace(brandName) ? "Unknown Brand" : brandName;
            var safeClinicName = string.IsNullOrWhiteSpace(clinicName) ? "Unknown Clinic" : clinicName;
            var brandIdLabel = brandId.HasValue ? brandId.Value.ToString() : "null";

            return $"{prefix} {safeBrandName} (ID: {brandIdLabel}) in online clinic {safeClinicName} (ID: {clinicId}).";
        }

        //Reschedule Function
        // An open PA assignment follows its doses: when doses pinned to it are rescheduled,
        // its TargetDate moves to the new date. Without this the assignment kept its old date,
        // sat in the PA's "Others" tab as overdue, and never reached Today on the new day.
        private void SyncAssignmentTargetDate(IEnumerable<long> scheduleIds, DateTime newDate)
        {
            var ids = scheduleIds.ToList();
            if (ids.Count == 0) return;
            var assignmentIds = _db.PAAssignmentSchedules
                .Where(l => ids.Contains(l.ScheduleId))
                .Select(l => l.AssignmentId)
                .Distinct()
                .ToList();
            if (assignmentIds.Count == 0) return;
            var open = _db.PAAssignments
                .Where(a => assignmentIds.Contains(a.Id) && !a.IsCompleted && !a.IsCancelled)
                .ToList();
            foreach (var a in open)
            {
                var moved = a.TargetDate?.Date != newDate.Date;
                a.TargetDate = newDate.Date;
                // PA Daily Route R7: an automatic date move clears the window (time TBD on the new
                // date, area kept) so a stale time never rides along to a different day.
                if (moved && a.IsScheduledVisit && a.WindowStart.HasValue)
                {
                    a.WindowStart = null;
                    VaccineAPI.Services.AssignmentAudit.Add(_db, "WindowCleared", a, "DOCTOR", a.DoctorId,
                        "Date moved to " + newDate.ToString("dd MMM yyyy") + "; visit time cleared, needs a new time");
                }
                if (moved) NotifyAssignmentMoved(a, newDate);
            }
            if (open.Count > 0)
                _db.SaveChanges();
        }

        // The assignment's date moved because its doses were rescheduled: tell the PA (unless the PA did it
        // themselves) and, for a scheduled home visit, the parent. The caller saves.
        private void NotifyAssignmentMoved(PAAssignment a, DateTime newDate)
        {
            var kid = _db.Childs.Find(a.ChildId);
            var name = kid?.Name ?? "A patient";
            var when = newDate.ToString("dd MMM");
            if (AuthContext.Current?.PaId != a.PersonalAssistantId)
                VaccineAPI.Services.NotifyHelper.Add(_db, "PaVisitChanged", "PA", a.PersonalAssistantId, "Visit date changed",
                    $"{name}: visit moved to {when}." + (a.IsScheduledVisit ? " A new time is needed." : ""), a.ChildId, a.ClinicId);
            if (a.IsScheduledVisit && kid != null)
                VaccineAPI.Services.NotifyHelper.Add(_db, "VisitChanged", "PARENT", kid.UserId, "Home visit updated",
                    $"{name}'s home visit has moved to {when}. The visit time will be confirmed.", a.ChildId, a.ClinicId);
        }

        private string ChangeDueDatesOfSchedule(
            ScheduleDTO scheduleDTO,
            Context db,
            Schedule dbSchedule,
            string mode,
            bool ignoreMaxAgeRule,
            bool ignoreMinAgeFromDOB,
            bool ignoreMinGapFromPreviousDose
        )
        {
            var daysDifference = Convert.ToInt32(
                (scheduleDTO.Date.Date - dbSchedule.Date.Date).TotalDays
            );
            var AllDoses = dbSchedule.Dose.Vaccine.Doses;
            string message;

            // FOR BCG Only or those vaccines who have only 1 dose
            if (AllDoses.Count == 1)
            {
                // for flu and typhoid
                if (IsInfiniteDose(dbSchedule.Dose))
                {
                    // BUG-11 — an infinite dose (Flu/Typhoid/Vitamin A) was rescheduled with no
                    // guards at all. It still cannot be moved before the child's DOB, or past its
                    // MaxAge (MinAge/MinGap don't apply — these are single, repeatable doses).
                    Dose infDose = dbSchedule.Dose;
                    if (scheduleDTO.Date.Date < dbSchedule.Child.DOB.Date)
                    {
                        message =
                            "Cannot reschedule to your selected date: "
                            + Convert.ToDateTime(scheduleDTO.Date.Date).ToString("dd-MM-yyyy")
                            + " because it is less than date of birth of child.";
                        return message;
                    }
                    if (infDose.MinAge > 0 && scheduleDTO.Date.Date < calculateDate(dbSchedule.Child.DOB, infDose.MinAge).Date && !ignoreMinAgeFromDOB)
                    {
                        message =
                            "Cannot reschedule to your selected date: "
                            + Convert.ToDateTime(scheduleDTO.Date.Date).ToString("dd-MM-yyyy")
                            + " because the minimum age of this vaccine from date of birth should be "
                            + DescribeGapInDays(infDose.MinAge) + ".";
                        return message;
                    }
                    if (infDose.MaxAge.HasValue && scheduleDTO.Date.Date > calculateDate(dbSchedule.Child.DOB, infDose.MaxAge.Value).Date && !ignoreMaxAgeRule)
                    {
                        message =
                            "Cannot reschedule to your selected date: "
                            + Convert.ToDateTime(scheduleDTO.Date.Date).ToString("dd-MM-yyyy")
                            + " because it is greater than the Max Age of dose.";
                        return message;
                    }

                    var TargetSchedule1 = db.Schedules
                        .Where(x => x.Id == dbSchedule.Id)
                        .FirstOrDefault();
                    TargetSchedule1.Date = TargetSchedule1.Date.AddDays(daysDifference);

                    _db.SaveChanges();
                    message = "ok";
                    return message;
                }
                else
                {
                    // check for reschedule backward from DateOfBirth
                    // if (scheduleDTO.Date < dbSchedule.Child.DOB)
                    //     throw new Exception("Cannot reschedule to your selected date: " +
                    //                 Convert.ToDateTime(scheduleDTO.Date.Date).ToString("dd-MM-yyyy") + " because it is less than date of birth of child.");
                    if (scheduleDTO.Date < dbSchedule.Child.DOB)
                    {
                        message =
                            "Cannot reschedule to your selected date: "
                            + Convert.ToDateTime(scheduleDTO.Date.Date).ToString("dd-MM-yyyy")
                            + " because it is less than date of birth of child.";
                        return message;
                    }
                    Dose d = AllDoses.ElementAt<Dose>(0);
                    var TargetSchedule = db.Schedules
                        .Include(x => x.Child)
                        .Where(x => x.ChildId == dbSchedule.ChildId && x.DoseId == d.Id)
                        .FirstOrDefault();
                    if (d.MaxAge.HasValue && scheduleDTO.Date.Date > calculateDate(TargetSchedule.Child.DOB, d.MaxAge.Value).Date && !ignoreMaxAgeRule)
                    {
                        message =
                            "Cannot reschedule to your selected date: "
                            + Convert.ToDateTime(scheduleDTO.Date.Date).ToString("dd-MM-yyyy")
                            + " because it is greater than the Max Age of dose.";
                        return message;
                    }

                    TargetSchedule.Date = TargetSchedule.Date.AddDays(daysDifference);
                    //  calculateDate(TargetSchedule.Date, daysDifference); //
                }
            }
            else
            {
                // forward rescheduling
                if (daysDifference > 0)
                {
                    AllDoses = AllDoses
                        .Where(x => x.DoseOrder >= dbSchedule.Dose.DoseOrder)
                        .ToList();
                    DateTime previousDate = Pkt.NowWall();

                    //foreach (var d in AllDoses)
                    for (int i = 0; i < AllDoses.Count; i++)
                    {
                        var d = AllDoses.ElementAt(i);
                        int? MinGap = d.MinGap;
                        var TargetSchedule = db.Schedules
                            .Include(x => x.Child)
                            .Where(x => x.ChildId == dbSchedule.ChildId && x.DoseId == d.Id)
                            .FirstOrDefault();

                        // if MinGap is this dose < MinAge of Previouse Dose; then dont reschedule
                        // stop updating date of a dose if minimum gap is valid
                        if (TargetSchedule != null)
                        {
                            if (i != 0)
                            {
                                // BUG-3: a null MinGap has no floor — advance the anchor and
                                // leave this dose in place (mirrors the give-cascade guard).
                                if (!MinGap.HasValue)
                                {
                                    previousDate = TargetSchedule.Date;
                                    continue;
                                }
                                // BUG-2 + BUG-10: decode the coded MinGap to a real floor date,
                                // then move the dose forward ONLY to that floor if it is genuinely
                                // too close — not by a blanket AddDays(daysDifference) over-shift.
                                var minGapFloor = calculateDate(previousDate.Date, MinGap.Value).Date;
                                if (TargetSchedule.Child != null && !IsInfiniteDose(d))
                                {
                                    // Min-age floor (SCHEDULE_MINAGE_FLOOR_SPEC.md), same rule as the give cascade.
                                    var kept = MinAgeFloor.ForMovedDose(db, MinAgeFloor.PathReschedule, TargetSchedule.ChildId,
                                        TargetSchedule.Child.Type, TargetSchedule.Child.DOB, d, TargetSchedule.Id,
                                        TargetSchedule.Date, minGapFloor);
                                    if (kept != TargetSchedule.Date.Date)
                                        TargetSchedule.Date = kept;
                                }
                                else if (TargetSchedule.Date.Date < minGapFloor)
                                    TargetSchedule.Date = minGapFloor;
                            }
                            else
                            {
                                // check for MaxAge of any Dose
                                if (d.MaxAge.HasValue && scheduleDTO.Date.Date > calculateDate(TargetSchedule.Child.DOB, d.MaxAge.Value).Date && !ignoreMaxAgeRule)
                                {
                                    message =
                                        "Cannot reschedule to your selected date: "
                                        + Convert.ToDateTime(scheduleDTO.Date.Date).ToString("dd-MM-yyyy")
                                        + " because it is greater than the Max Age of dose.";
                                    return message;
                                }
                                TargetSchedule.Date = TargetSchedule.Date.AddDays(daysDifference);
                                //calculateDate(TargetSchedule.Date,
                                // daysDifference); //
                            }
                            previousDate = TargetSchedule.Date;
                        }
                    }
                }
                else
                // backward rescheduling
                {
                    // find that dose and its previous dose
                    AllDoses = AllDoses
                        .Where(x => x.DoseOrder <= dbSchedule.Dose.DoseOrder)
                        .OrderBy(x => x.DoseOrder)
                        .ToList();

                    // if we rescdule the first dose of any vaccine
                    if (AllDoses.Count == 1)
                    {
                        Dose d = AllDoses.ElementAt<Dose>(0);
                        var FirstDoseSchedule = db.Schedules
                            .Include(x => x.Child)
                            .Where(x => x.ChildId == dbSchedule.ChildId && x.DoseId == d.Id)
                            .FirstOrDefault();

                        if (scheduleDTO.Date.Date < FirstDoseSchedule.Child.DOB.Date)
                        {
                            message =
                                "Cannot reschedule to your selected date: "
                                + Convert.ToDateTime(scheduleDTO.Date.Date).ToString("dd-MM-yyyy")
                                + " because it is less than date of birth of child.";
                            return message;
                        }
                        else if (scheduleDTO.Date.Date < calculateDate(FirstDoseSchedule.Child.DOB, d.MinAge).Date && !ignoreMinAgeFromDOB)
                        {
                            message =
                                "Cannot reschedule to your selected date: "
                                + Convert.ToDateTime(scheduleDTO.Date.Date).ToString("dd-MM-yyyy")
                                + " because the minimum age of this vaccine from date of birth should be "
                                + DescribeGapInDays(d.MinAge) + ".";
                            return message;
                        }
                        else
                            FirstDoseSchedule.Date = FirstDoseSchedule.Date.AddDays(daysDifference);
                        // calculateDate(FirstDoseSchedule.Date,
                        // daysDifference);
                    }
                    else
                    // if we rescdule other than first dose of any vaccine
                    {
                        var lastDose = AllDoses.Last<Dose>();
                        var secondLastDose = AllDoses.ElementAt(AllDoses.Count - 2);

                        var TargetSchedule = db.Schedules
                            .Include(x => x.Child)
                            .Where(x => x.ChildId == dbSchedule.ChildId && x.DoseId == lastDose.Id)
                            .FirstOrDefault();
                        var TargetSchedulePrevious = db.Schedules
                            .Where(
                                x =>
                                    x.ChildId == dbSchedule.ChildId && x.DoseId == secondLastDose.Id
                            )
                            .FirstOrDefault();

                        // check for MaxAge of any Dose
                        if (TargetSchedule != null && lastDose.MaxAge.HasValue && scheduleDTO.Date.Date > calculateDate(TargetSchedule.Child.DOB, lastDose.MaxAge.Value).Date && !ignoreMaxAgeRule)
                        {
                            message =
                                "Cannot reschedule to your selected date: "
                                + Convert.ToDateTime(scheduleDTO.Date.Date).ToString("dd-MM-yyyy")
                                + " because it is greater than the Max Age of dose.";
                            return message;
                        }

                        // check for MinAge from DOB of the target dose — mirror the first-dose
                        // branch above; a later dose must not be pulled below its own age floor.
                        if (TargetSchedule != null && scheduleDTO.Date.Date < calculateDate(TargetSchedule.Child.DOB, lastDose.MinAge).Date && !ignoreMinAgeFromDOB)
                        {
                            message =
                                "Cannot reschedule to your selected date: "
                                + Convert.ToDateTime(scheduleDTO.Date.Date).ToString("dd-MM-yyyy")
                                + " because the minimum age of this vaccine from date of birth should be "
                                + DescribeGapInDays(lastDose.MinAge) + ".";
                            return message;
                        }

                        if (TargetSchedulePrevious != null)
                        {
                            DateTime previousDoseDate = TargetSchedulePrevious.IsDone && TargetSchedulePrevious.GivenDate.HasValue
                                ? TargetSchedulePrevious.GivenDate.Value.Date
                                : TargetSchedulePrevious.Date.Date;

                            if (scheduleDTO.Date.Date <= previousDoseDate)
                            {
                                message =
                                    "Cannot reschedule to your selected date: "
                                    + Convert.ToDateTime(scheduleDTO.Date.Date).ToString("dd-MM-yyyy")
                                    + " because it is before or on the same date as the previous dose.";
                                return message;
                            }
                        }

                        if (TargetSchedulePrevious != null && lastDose.MinGap.HasValue)
                        {
                            DateTime previousDoseAnchor = TargetSchedulePrevious.IsDone && TargetSchedulePrevious.GivenDate.HasValue
                                ? TargetSchedulePrevious.GivenDate.Value.Date
                                : TargetSchedulePrevious.Date.Date;

                            DateTime minimumAllowedDate = calculateDate(previousDoseAnchor, lastDose.MinGap.Value);

                            if (scheduleDTO.Date.Date < minimumAllowedDate.Date && !ignoreMinGapFromPreviousDose)
                            {
                                message =
                                    "Cannot reschedule to your selected date: "
                                    + Convert.ToDateTime(scheduleDTO.Date.Date).ToString("dd-MM-yyyy")
                                    + " because the minimum gap from the previous dose of this vaccine should be "
                                    + DescribeGapInDays(lastDose.MinGap.Value) + ".";
                                return message;
                            }
                        }
                        if (TargetSchedule != null)
                            TargetSchedule.Date = TargetSchedule.Date.AddDays(daysDifference);
                        // calculateDate(TargetSchedule.Date,
                        // daysDifference);
                    }
                }
            }
            db.SaveChanges();
            return "ok";
        }

        [Owns(OwnerKind.Child, "ChildId")]
        [Owns(OwnerKind.Schedule, "Id")]
        [HttpPut("Reschedule")]
        public Response<ScheduleDTO> Reschedule(
            ScheduleDTO scheduleDTO,
            [FromQuery] bool ignoreMaxAgeRule = false,
            [FromQuery] bool ignoreMinAgeFromDOB = false,
            [FromQuery] bool ignoreMinGapFromPreviousDose = false,
            [FromQuery] bool isParent = false
        )
        {
            {
                if (isParent)
                {
                    ignoreMaxAgeRule = false;
                    ignoreMinAgeFromDOB = false;
                    ignoreMinGapFromPreviousDose = false;
                }
                // Step 5 — PA cannot bypass ignore flags on reschedule
                if (scheduleDTO.PaId.HasValue)
                {
                    ignoreMaxAgeRule = false;
                    ignoreMinAgeFromDOB = false;
                    ignoreMinGapFromPreviousDose = false;
                }
                var dbSchedule = _db.Schedules
                    .Include(x => x.Dose)
                    .Include(x => x.Child)
                    .Where(x => x.Id == scheduleDTO.Id)
                    .FirstOrDefault();
                var dbDose = _db.Doses.Include(X => X.Vaccine).ToList();
                var dbVacc = _db.Vaccines.Include(x => x.Doses).ToList();
                var message = ChangeDueDatesOfSchedule(
                    scheduleDTO,
                    _db,
                    dbSchedule,
                    "single",
                    ignoreMaxAgeRule,
                    ignoreMinAgeFromDOB,
                    ignoreMinGapFromPreviousDose
                );
                if (message == "ok")
                {
                    SyncAssignmentTargetDate(new[] { scheduleDTO.Id }, scheduleDTO.Date);
                    return new Response<ScheduleDTO>(true, "schedule updated successfully.", null);
                }
                else
                    return new Response<ScheduleDTO>(false, message, null)
                    { RuleCode = RuleCodeForRescheduleMessage(message) };
            }
        }

        [Owns(OwnerKind.Child, "ChildId")]
        [HttpDelete("{ChildId}/{DoseId}/{Date}")]
        public async Task<Response<List<Schedule>>> Delete(long ChildId, long DoseId, string date, [FromQuery] long? paId = null, [FromQuery] long? doctorId = null)
        {
            // PA permission check
            if (paId.HasValue)
            {
                var paPerm = _db.PaPermissions.FirstOrDefault(p => p.PaId == paId.Value);
                if (paPerm == null || !paPerm.EditVaccineSchedule)
                    return new Response<List<Schedule>>(false, "You do not have permission to remove vaccines from the schedule.", null);
            }

            DateTime dateOfInjection = DateTime.ParseExact(date, "dd-MM-yyyy", null);
            var dose = await _db.Doses.Include(x => x.Vaccine).FirstOrDefaultAsync(d => d.Id == DoseId);
            if (dose == null)
                return new Response<List<Schedule>>(false, "Dose not found.", null);
            bool isInfinite = InfiniteDoseCleanup.IsInfiniteDoseName(dose.Name);

            if (isInfinite)
            {
                var undoneCountBefore = await _db.Schedules
                    .Where(x => x.ChildId == ChildId
                        && x.Dose.VaccineId == dose.VaccineId
                        && x.IsDone == false
                        && x.IsSkip != true)
                    .CountAsync();

                if (undoneCountBefore == 0)
                {
                    return new Response<List<Schedule>>(false, "No undone infinite doses found.", null);
                }

                InfiniteDoseCleanup.RemoveExtraUndoneRows(_db, ChildId, dose.VaccineId, dateOfInjection);

                if (paId.HasValue && doctorId.HasValue)
                {
                    var doseName = dose.Name ?? dose.Vaccine?.Name ?? $"Dose {DoseId}";
                    _db.PaActivityLogs.Add(new PaActivityLog
                    {
                        PaId = paId.Value,
                        DoctorId = doctorId.Value,
                        ClinicId = null,
                        PatientId = ChildId,
                        ActionCode = "SCHEDULE_REMOVE_VACCINE",
                        Description = $"Removed {doseName} from schedule for patient {ChildId}",
                        Notes = "",
                        IsReversal = false,
                        ActionDate = DateTime.UtcNow
                    });
                }

                await _db.SaveChangesAsync();
                return new Response<List<Schedule>>(true, "Only one infinite dose left as undone.", null);
            }
            else
            {
                var objList = await _db.Schedules
                    .Include(x => x.Dose)
                    .Where(x => x.ChildId == ChildId)
                    .Where(x => x.DoseId == DoseId)
                    .Where(x => x.IsDone == false)
                    .ToListAsync();

                var futureDoses = objList.Where(x => x.Date > dateOfInjection).ToList();

                if (!futureDoses.Any())
                {
                    return new Response<List<Schedule>>(false, "No future doses found to delete.", null);
                }
                _db.Schedules.RemoveRange(futureDoses);

                if (paId.HasValue && doctorId.HasValue)
                {
                    var doseName = dose.Name ?? dose.Vaccine?.Name ?? $"Dose {DoseId}";
                    _db.PaActivityLogs.Add(new PaActivityLog
                    {
                        PaId = paId.Value,
                        DoctorId = doctorId.Value,
                        ClinicId = null,
                        PatientId = ChildId,
                        ActionCode = "SCHEDULE_REMOVE_VACCINE",
                        Description = $"Removed {doseName} from schedule for patient {ChildId}",
                        Notes = "",
                        IsReversal = false,
                        ActionDate = DateTime.UtcNow
                    });
                }

                await _db.SaveChangesAsync();
                return new Response<List<Schedule>>(true, null, futureDoses);
            }
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Clinic, "OnlineClinicId")]
        [Owns(OwnerKind.Doctor, "doctorId")]
        [HttpGet("alert/{GapDays}/{OnlineClinicId}")]
        public Response<IEnumerable<ScheduleDTO>> GetAlert(DateTime inputDate, int GapDays, long OnlineClinicId, long? paId = null, long? doctorId = null)
        {
            {
                if (!CallerOwnsClinic(OnlineClinicId, paId, doctorId))
                {
                    return new Response<IEnumerable<ScheduleDTO>>(false, "Not authorized for this clinic.", null);
                }
                List<Schedule> schedules = GetAlertData(inputDate, GapDays, OnlineClinicId, _db);
                IEnumerable<ScheduleDTO> scheduleDTO = _mapper.Map<IEnumerable<ScheduleDTO>>(
                        schedules
                    );
                return new Response<IEnumerable<ScheduleDTO>>(true, null, scheduleDTO);
            }
        }

        // Confirms the requesting PA/doctor is actually assigned to (PA: PaAccess row) or owns
        // (Doctor: Clinics.DoctorId) OnlineClinicId, before any alert view/send endpoint acts on
        // it. Delegates to the shared ClinicAccessGuard (also used by FollowUpController and
        // BirthdayController) — kept as a thin wrapper here so existing call sites in this file
        // don't need to change.
        private bool CallerOwnsClinic(long clinicId, long? paId, long? doctorId)
        {
            return ClinicAccessGuard.CallerOwnsClinic(_db, clinicId, paId, doctorId);
        }

        private static List<Schedule> GetAlertData(DateTime inputDate, int GapDays, long OnlineClinicId, Context db)
        {
            List<Schedule> schedules = new List<Schedule>();
            var doctor = db.Clinics
               .Where(x => x.Id == OnlineClinicId)
               .Include(x => x.Doctor)
               .First<Clinic>()
               .Doctor;
            var clinics = db.Clinics.Where(x => x.DoctorId == doctor.Id).ToList();
            long[] ClinicIDs = clinics.Select(x => x.Id).ToArray<long>();
            schedules = AlertWindow(
                    db.Schedules
                        .Include(x => x.Child)
                        .ThenInclude(x => x.User)
                        .Include(x => x.Dose)
                        .Where(c => c.Child.ClinicId == OnlineClinicId),
                    inputDate, GapDays)
                .OrderBy(x => x.Child.Name)
                .ThenBy(x => x.Date)
                .ToList<Schedule>();
            Dictionary<string, string> map = AddDoseNames(schedules);
            List<Schedule> listOfSchedules = removeDuplicateRecords(schedules, map);
            return listOfSchedules;
        }

        // Same date-window filters as GetAlertData, but returns one row per due dose (not
        // collapsed to one row per child) and includes Clinic/Doctor so ParentAlertEmail can
        // show each dose's own date and the clinic's branding, instead of the single
        // last-iterated date GetAlertData's collapsed rows would give it.
        private static List<Schedule> GetRawAlertSchedules(DateTime inputDate, int GapDays, long OnlineClinicId, Context db)
        {
            IQueryable<Schedule> query = db.Schedules
                .Include(x => x.Child)
                .ThenInclude(x => x.User)
                .Include(x => x.Child)
                .ThenInclude(x => x.Clinic)
                .ThenInclude(x => x.Doctor)
                .ThenInclude(x => x.User)
                .Include(x => x.Dose)
                .Where(c => c.Child.ClinicId == OnlineClinicId);

            return AlertWindow(query, inputDate, GapDays)
                .OrderBy(x => x.Child.Name).ThenBy(x => x.Date).ToList();
        }

        // The alert list's filter, shared by the list (GetAlertData), the bulk email (alert2) and the
        // single email (alertone), so a child on the list can always be emailed: picked day (GapDays 0)
        // or range, compared by calendar day, not given, not skipped, child active.
        private static IQueryable<Schedule> AlertWindow(IQueryable<Schedule> query, DateTime inputDate, int GapDays)
        {
            DateTime AddedDateTime = inputDate.AddDays(GapDays);
            query = query.Where(c => c.IsDone != true && c.IsSkip != true && c.Child.IsInactive != true);
            if (GapDays == 0)
                return query.Where(c => c.Date.Date == inputDate.Date);
            if (GapDays > 0)
            {
                AddedDateTime = AddedDateTime.AddDays(1);
                return query.Where(c => c.Date.Date > inputDate.Date && c.Date.Date <= AddedDateTime.Date);
            }
            return query.Where(c => c.Date < inputDate.Date && c.Date >= AddedDateTime);
        }

        ///////////////
       [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
       [Owns(OwnerKind.Clinic, "OnlineClinicId")]
       [HttpGet("alert2/{GapDays}/{OnlineClinicId}")]
        public Response<IEnumerable<ChildDTO>> GetAlert2(int GapDays, long OnlineClinicId, DateTime? inputDate = null)
        {
            // Emails exactly the children the alert list shows for the picked day/range (same filter,
            // GetRawAlertSchedules). No inputDate (old clients) = today PKT.
            var dueToday = GetRawAlertSchedules(inputDate ?? Pkt.Today(), GapDays, OnlineClinicId, _db);

            var childInfoDTOs = new List<ChildDTO>();
            var emailedScheduleIds = new List<long>();
            foreach (var group in dueToday.GroupBy(s => s.ChildId))
            {
                var dbChild = group.First().Child;
                childInfoDTOs.Add(new ChildDTO
                {
                    Id = dbChild.Id,
                    Name = dbChild.Name,
                    Email = dbChild.Email,
                    ClinicId = dbChild.ClinicId,
                    MobileNumber = dbChild.User?.MobileNumber,
                    Password = dbChild.User?.Password,
                    UserId = dbChild.UserId
                });

                if (string.IsNullOrEmpty(dbChild.Email))
                    continue;

                try
                {
                    var dueDoses = group
                        .Select(s => (DoseName: s.Dose.Name, Date: s.Date))
                        .ToList();
                    var linkToken = LinkLoginToken.Generate(dbChild.UserId, dbChild.Id, LinkLoginSecret());
                    UserEmail.ParentAlertEmail(dueDoses, dbChild, linkToken, _host.ContentRootPath, _db);
                    emailedScheduleIds.AddRange(group.Select(s => s.Id));
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Error sending email: " + ex.Message);
                }
            }

            StampScheduleEmailSent(emailedScheduleIds);
            return new Response<IEnumerable<ChildDTO>>(true, null, childInfoDTOs);
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Child, "ChildId")]
        [HttpGet("alertone/{ChildId}")]
        public Response<object> SendAlertEmail(long ChildId, long? paId = null, long? doctorId = null, DateTime? inputDate = null, int GapDays = 0)
        {
            var child = _db.Childs
                .Include(c => c.Clinic)
                    .ThenInclude(cl => cl.Doctor)
                        .ThenInclude(d => d.User)
                .Include(c => c.User)
                .FirstOrDefault(c => c.Id == ChildId);

            if (child == null || string.IsNullOrEmpty(child.Email))
            {
                return new Response<object>(false, "Child not found or email is missing.", null);
            }

            if (!CallerOwnsClinic(child.ClinicId, paId, doctorId))
            {
                return new Response<object>(false, "Not authorized for this clinic.", null);
            }

            // Same filter as the alert list for the picked day/range (AlertWindow). No inputDate (old
            // clients) = today PKT.
            var todaySchedules = AlertWindow(
                    _db.Schedules.Where(s => s.ChildId == ChildId), inputDate ?? Pkt.Today(), GapDays)
                .Include(s => s.Dose)
                .OrderBy(s => s.Date)
                .ToList();

            if (!todaySchedules.Any())
            {
                return new Response<object>(false, "No due vaccine found for the selected date.", null);
            }

            try
            {
                var dueDoses = todaySchedules
                    .Select(s => (DoseName: s.Dose.Name, Date: s.Date))
                    .ToList();
                var linkToken = LinkLoginToken.Generate(child.UserId, child.Id, LinkLoginSecret());
                UserEmail.ParentAlertEmail(dueDoses, child, linkToken, _host.ContentRootPath, _db);
                StampScheduleEmailSent(todaySchedules.Select(s => s.Id).ToList());
                return new Response<object>(true, "Email sent successfully.", new
                {
                    child.Id,
                    child.Email
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error sending email: " + ex.Message);
                return new Response<object>(false, "Failed to send email.", null);
            }
        }

        // Email tick on the alert pages: stamp every schedule an alert email covered (the list row
        // is the child's first due schedule, which is among them). A stamp failure never fails the send.
        private void StampScheduleEmailSent(List<long> scheduleIds)
        {
            if (scheduleIds == null || scheduleIds.Count == 0) return;
            try
            {
                var now = DateTime.UtcNow;
                foreach (var s in _db.Schedules.Where(x => scheduleIds.Contains(x.Id)).ToList())
                    s.EmailSentAt = now;
                _db.SaveChanges();
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error stamping EmailSentAt: " + ex.Message);
            }
        }

        private static Dictionary<String, String> AddDoseNames(List<Schedule> schedules)
        {
            Dictionary<String, String> map = new Dictionary<string, string>();
            long childId = 0;
            foreach (Schedule s in schedules)
            {
                if (!map.ContainsKey(s.ChildId.ToString()))
                {
                    map.Add(s.ChildId.ToString(), s.Dose.Name);
                }
                else
                {
                    string name = map[s.ChildId.ToString()];
                    name += ", " + s.Dose.Name;
                    map[s.ChildId.ToString()] = name;
                }
                childId = s.ChildId;
            }
            return map;
        }

        private static List<Schedule> removeDuplicateRecords(
            List<Schedule> schedules,
            Dictionary<String, String> map
        )
        {
            List<Schedule> uniqueSchedule = new List<Schedule>();

            // Dictionary<String, String> phoneAndMsg = new Dictionary<string, string>();
            Queue<Schedule> myQueue = new Queue<Schedule>();
            long childId = 0;
            foreach (Schedule s in schedules)
            {
                if (childId != s.ChildId)
                {
                    // Console.WriteLine();
                    // Console.WriteLine(s.Child.Id);
                    // Console.WriteLine(s.Child.Name);
                    // Console.WriteLine(s.Dose.Name);
                    string name = map[s.ChildId.ToString()];
                    s.Dose.Name = name;
                    uniqueSchedule.Add(s);

                    string sms = "Reminder: Vaccination for ";
                    sms += s.Child.Name + " is due on " + s.Date;
                    sms += " (" + name + " )";
                    // phoneAndMsg.Add(s.Child.User.MobileNumber.ToString(), sms);
                    // Console.WriteLine(s.Child.Name);
                    // Console.WriteLine(name);
                }
                childId = s.ChildId;
            }
            return uniqueSchedule;
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Clinic, "OnlineClinicId")]
        [Owns(OwnerKind.Doctor, "doctorId")]
        [HttpGet("sms-alert/{GapDays}/{OnlineClinicId}")]
        public Response<IEnumerable<ScheduleDTO>> SendSMSAlertToParent(
            DateTime inputDate,
            int GapDays,
            int OnlineClinicId,
            long? paId = null,
            long? doctorId = null
        )
        {
            {
                if (!CallerOwnsClinic(OnlineClinicId, paId, doctorId))
                {
                    return new Response<IEnumerable<ScheduleDTO>>(false, "Not authorized for this clinic.", null);
                }
                List<Schedule> Schedules = GetAlertData(inputDate, GapDays, OnlineClinicId, _db);
                List<Schedule> rawSchedules = GetRawAlertSchedules(inputDate, GapDays, OnlineClinicId, _db);
                var rawChildren = rawSchedules.Select(x => x.Child).Distinct().ToList();
                foreach (var child in rawChildren)
                {
                    if (child.Email != "")
                    {
                        var dueDoses = rawSchedules
                            .Where(x => x.ChildId == child.Id)
                            .Select(x => (DoseName: x.Dose.Name, Date: x.Date))
                            .ToList();
                        var linkToken = LinkLoginToken.Generate(child.UserId, child.Id, LinkLoginSecret());
                        UserEmail.ParentAlertEmail(dueDoses, child, linkToken, _host.ContentRootPath, _db);
                    }
                }
                List<ScheduleDTO> scheduleDtos = _mapper.Map<List<ScheduleDTO>>(Schedules);
                return new Response<IEnumerable<ScheduleDTO>>(true, null, scheduleDtos);
            }
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Child, "childId")]
        [HttpGet("individual-sms-alert/{GapDays}/{childId}")]
        public Response<IEnumerable<ScheduleDTO>> SendSMSAlertToOneChild(int GapDays, int childId, long? paId = null, long? doctorId = null)
        {
            {
                var ownerCheckChild = _db.Childs.FirstOrDefault(c => c.Id == childId);
                if (ownerCheckChild == null || !CallerOwnsClinic(ownerCheckChild.ClinicId, paId, doctorId))
                {
                    return new Response<IEnumerable<ScheduleDTO>>(false, "Not authorized for this clinic.", null);
                }

                IEnumerable<Schedule> Schedules = new List<Schedule>();
                DateTime AddedDateTime = Pkt.NowWall().AddDays(GapDays);
                DateTime pakistanDate = Pkt.NowWall().Date;
                if (GapDays == 0)
                {
                    Schedules = _db.Schedules
                        .Include("Child")
                        .Include("Dose")
                        .Where(sc => sc.ChildId == childId)
                        .Where(sc => sc.Date == pakistanDate)
                        .Where(sc => sc.IsDone == false)
                        .OrderBy(x => x.Child.Id)
                        .ThenBy(y => y.Date)
                        .ToList<Schedule>();
                }
                if (GapDays > 0)
                {
                    Schedules = _db.Schedules
                        .Include("Child")
                        .Include("Dose")
                        .Where(sc => sc.ChildId == childId)
                        .Where(sc => sc.IsDone == false)
                        .Where(sc => sc.Date >= pakistanDate && sc.Date <= AddedDateTime)
                        .OrderBy(x => x.Child.Id)
                        .ThenBy(y => y.Date)
                        .ToList<Schedule>();
                }
                if (GapDays < 0)
                {
                    Schedules = _db.Schedules
                        .Include("Child")
                        .Include("Dose")
                        .Where(sc => sc.ChildId == childId)
                        .Where(sc => sc.IsDone == false)
                        .Where(sc => sc.Date <= pakistanDate && sc.Date >= AddedDateTime)
                        .OrderBy(x => x.Child.Id)
                        .ThenBy(y => y.Date)
                        .ToList<Schedule>();
                }

                var doseName = "";
                DateTime scheduleDate = new DateTime();
                var dbChild = _db.Childs
                    .Include(x => x.User)
                    .Include(x => x.Clinic)
                    .Where(x => x.Id == childId)
                    .FirstOrDefault();
                var Childdoctor = _db.Clinics
                    .Include(x => x.Doctor)
                    .Where(x => x.Id == dbChild.ClinicId)
                    .FirstOrDefault();
                var doctorUser = _db.Doctors
                    .Include(x => x.User)
                    .Where(x => x.Id == dbChild.Clinic.DoctorId)
                    .FirstOrDefault();

                foreach (var schedule in Schedules)
                {
                    doseName += schedule.Dose.Name.Trim() + ", ";
                    scheduleDate = schedule.Date;
                }

                List<ScheduleDTO> scheduleDtos = _mapper.Map<List<ScheduleDTO>>(Schedules);
                return new Response<IEnumerable<ScheduleDTO>>(true, null, scheduleDtos);
            }
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Clinic, "OnlineClinicId")]
        [Owns(OwnerKind.Doctor, "doctorId")]
        [HttpGet("send-msg/{GapDays}/{OnlineClinicId}")]
        public Response<List<Messages>> SendMessages(int GapDays, long OnlineClinicId, long? paId = null, long? doctorId = null)
        {
            if (!CallerOwnsClinic(OnlineClinicId, paId, doctorId))
            {
                return new Response<List<Messages>>(false, "Not authorized for this clinic.", null);
            }

            List<Schedule> schedules = new List<Schedule>();
            long[] ClinicIDs = new long[] { OnlineClinicId };
            DateTime CurrentPakDateTime = Pkt.NowWall();
            DateTime AddedDateTime = CurrentPakDateTime.AddDays(GapDays);
            DateTime NextDayTime = (CurrentPakDateTime.AddDays(1)).Date;

            if (GapDays == 0)
            {
                schedules = _db.Schedules
                    .Include(x => x.Child)
                    .ThenInclude(x => x.User)
                    .Include(x => x.Dose)
                    .Where(c => ClinicIDs.Contains(c.Child.ClinicId))
                    .Where(c => c.Date.Date == CurrentPakDateTime.Date)
                    .Where(c => c.IsDone != true && c.IsSkip != true)
                    .OrderBy(x => x.Child.Id)
                    .ThenBy(x => x.Date)
                    .ToList<Schedule>();

                var sc = _db.Schedules
                    .Include(c => c.Child)
                    .ThenInclude(c => c.User)
                    .Include(c => c.Dose)
                    .Where(c => ClinicIDs.Contains(c.Child.ClinicId))
                    .Where(c => c.IsDone != true && c.IsSkip != true)
                    .OrderBy(x => x.Child.Id)
                    .ThenBy(x => x.Date)
                    .ToList<Schedule>();

                schedules.AddRange(sc);
            }

            Dictionary<String, String> map = new Dictionary<string, string>();

            long childId = 0;
            foreach (Schedule s in schedules)
            {
                if (!map.ContainsKey(s.ChildId.ToString()))
                {
                    map.Add(s.ChildId.ToString(), s.Dose.Name);
                }
                else
                {
                    string name = map[s.ChildId.ToString()];
                    name += ", " + s.Dose.Name;
                    map[s.ChildId.ToString()] = name;
                }
                childId = s.ChildId;
            }

            List<Schedule> uniqueSchedule = new List<Schedule>();
            Dictionary<String, String> phoneAndMsg = new Dictionary<string, string>();
            List<Messages> listMessages = new List<Messages>();

            childId = 0;
            foreach (Schedule s in schedules)
            {
                if (childId != s.ChildId && s.Child.IsInactive != true)
                {
                    string name = map[s.ChildId.ToString()];
                    s.Dose.Name = name;
                    uniqueSchedule.Add(s);

                    string sms = "Reminder: Vaccination for ";
                    sms += s.Child.Name + " is due on " + s.Date.ToString("dd-MM-yyyy");
                    sms += " (" + name + " )";

                    Messages messages = new Messages();
                    messages.SMS = sms;
                    messages.ChildId = s.ChildId;
                    messages.MobileNumber = s.Child.User.MobileNumber;
                    listMessages.Add(messages);
                }
                childId = s.ChildId;
            }
            return new Response<List<Messages>>(true, null, listMessages);
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Clinic, "id")]
        [HttpPatch("{id}")]
        public async Task<ActionResult<IEnumerable<long>>> GetChildIdsWithSchedulesFromClinic(long id, [FromQuery] string fromDate, [FromQuery] string toDate)
        {
            try
            {
                var parsedFromDate = DateTime.Parse(fromDate);
                var parsedToDate = DateTime.Parse(toDate);

                // Query the database to find the children IDs associated with the clinic ID
                var childIds = await _db.Childs
                                        .Where(c => c.ClinicId == id)
                                        .Select(c => c.Id)
                                        .ToListAsync();

                if (childIds == null || !childIds.Any())
                {
                    return NotFound("No children found for the provided clinic ID");
                }

                List<long> childIdsWithSchedules = new List<long>();

                // Loop through each child ID
                foreach (var childId in childIds)
                {
                    var schedules = await _db.Schedules
                                            .Where(c => c.ChildId == childId && c.IsDone == false && c.Date >= parsedFromDate && c.Date <= parsedToDate)
                                            .ToListAsync();
                    if (schedules.Any())
                    {
                        var daysToAdd = parsedToDate.AddDays(1);
                        foreach (var schedule in schedules)
                        {
                            schedule.Date = daysToAdd;
                        }
                        await _db.SaveChangesAsync();
                    }

                    // For now, let's just add the child ID to the list
                    childIdsWithSchedules.Add(childId);
                }

                return Ok(childIdsWithSchedules);
            }
            catch (Exception ex)
            {
                return StatusCode(500, $"An error occurred while retrieving child IDs: {ex.Message}");
            }
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Child, "childId")]
        [HttpGet("doses-for-child/{childId}/{onlineClinicId}")]
        public Response<List<DoseDTO>> GetAllDosesDueForChild(int childId, long onlineClinicId, DateTime? date = null, long? paId = null, long? doctorId = null)
        {
            DateTime selectedDate = date?.Date ?? Pkt.Today();

            // Fetch the child with their associated clinic and doctor
            var child = _db.Childs
                .Include(c => c.Clinic)
                .ThenInclude(clinic => clinic.Doctor) // Include the doctor associated with the clinic
                .Include(c => c.User) // Include the user associated with the child
                .FirstOrDefault(c => c.Id == childId);

            if (child == null)
            {
                return new Response<List<DoseDTO>>(false, "Child not found.", null);
            }

            if (!CallerOwnsClinic(onlineClinicId, paId, doctorId))
            {
                return new Response<List<DoseDTO>>(false, "Not authorized for this clinic.", null);
            }

            // Fetch schedules for the child on the selected date and for the specific clinic
            var schedules = _db.Schedules
                .Include(s => s.Dose)
                .ThenInclude(dose => dose.Vaccine) // Include vaccine details
                .Include(s => s.Child.Clinic.Doctor) // Include clinic and doctor details
                .Where(s => s.ChildId == childId &&
                            s.Child.ClinicId == onlineClinicId && // Filter by the current online clinic
                            (s.IsDone == false || s.IsDone == null) &&
                            (s.IsSkip == false || s.IsSkip == null) &&
                            s.Date.Date == selectedDate)
                .OrderBy(s => s.Date)
                .ToList();

            // Map schedules to DoseDTO
            var doseDtos = schedules
                .Select(s => new DoseDTO
                {
                    Id = s.Dose.Id,
                    Name = s.Dose.Name,
                    CountryCode = s.Child.User.CountryCode ?? "+92",    // Use child's user info
                    PhoneNumber = s.Child.User.MobileNumber ?? "Unknown",
                    Vaccine = _mapper.Map<VaccineDTO>(s.Dose.Vaccine),
                    Clinic = new ClinicDTO // Include clinic details in the response
                    {
                        Id = s.Child.Clinic.Id,
                        Name = s.Child.Clinic.Name,
                        PhoneNumber = s.Child.Clinic.PhoneNumber,
                        DoctorName = s.Child.Clinic.Doctor?.DisplayName ?? "Unknown Doctor"
                    }
                })
                .ToList();

            if (!doseDtos.Any())
            {
                return new Response<List<DoseDTO>>(false, $"No doses due on {selectedDate:yyyy-MM-dd} for the given child ID and clinic.", null);
            }

            // Stamp a signed magic-link token onto every dose so VacDoc can build
            // a login-bypassing deep link into this child's vaccine page in the
            // WhatsApp reminder. Keyed by the child's parent UserId + child Id.
            var linkToken = LinkLoginToken.Generate(child.UserId, child.Id, LinkLoginSecret());
            foreach (var d in doseDtos)
            {
                d.LinkToken = linkToken;
                d.ChildId = child.Id;
            }

            // Prepare the response message
            var doctorName = child.Clinic?.Doctor?.DisplayName ?? "Unknown Doctor";
            var clinicName = child.Clinic?.Name ?? "Unknown Clinic";
            var clinicPhoneNumber = child.Clinic?.PhoneNumber ?? "Unknown Phone Number";
            var message = $"Doses due for {child.Name} at {clinicName} (Phone: {clinicPhoneNumber}) by Dr. {doctorName}.";

            return new Response<List<DoseDTO>>(true, message, doseDtos);
        }

        // Fresh per-channel stamps for one alert row, read just before a send so the
        // "already sent today" warning sees another user's send.
        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [HttpGet("{id}/alert-status")]
        public Response<object> GetAlertStatus(long id)
        {
            var s = _db.Schedules.AsNoTracking().Where(x => x.Id == id)
                .Select(x => new { x.Id, x.AlertSentAt, x.EmailSentAt, x.SmsSentAt, x.CallAt }).FirstOrDefault();
            if (s == null) return new Response<object>(false, "Schedule not found.", null);
            return new Response<object>(true, null, s);
        }

        // Persists "alert sent" status so the WhatsApp tick on the alert pages survives
        // reload/logout-login instead of living only in frontend memory. Called fire-and-forget
        // right after the WhatsApp deep link is opened; overwrites AlertSentAt on every resend
        // (no send history/log — see Schedule.AlertSentAt).
        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [HttpPost("{id}/mark-alert-sent")]
        // channel: whatsapp (default, what old clients send), sms or call. Email is stamped by the
        // email endpoints themselves.
        public Response<object> MarkAlertSent(long id, string channel = "whatsapp")
        {
            var schedule = _db.Schedules.FirstOrDefault(s => s.Id == id);
            if (schedule == null)
            {
                return new Response<object>(false, "Schedule not found.", null);
            }
            var now = DateTime.UtcNow;
            switch ((channel ?? "").ToLowerInvariant())
            {
                case "sms": schedule.SmsSentAt = now; break;
                case "call": schedule.CallAt = now; break;
                default: schedule.AlertSentAt = now; break;
            }
            _db.SaveChanges();
            return new Response<object>(true, null, new { schedule.Id, schedule.AlertSentAt, schedule.SmsSentAt, schedule.CallAt, schedule.EmailSentAt });
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Doctor, "doctorId")]
        [HttpGet("doctor-sales-pdf/{doctorId}")]
        public IActionResult GetDoctorSalesPdf(long doctorId)
        {
            try
            {
                var today = Pkt.Today();
                var schedules = _db.Schedules
                    .Include(s => s.Child)
                    .Include(s => s.Dose)
                        .ThenInclude(d => d.Vaccine)
                    .Include(s => s.Brand)
                        .ThenInclude(b => b.BrandAmounts)
                    .Where(s => s.Child.Clinic.DoctorId == doctorId
                            && s.GivenDate.HasValue
                            && s.GivenDate.Value.Date == today
                            && s.IsDone == true)
                    .OrderBy(s => s.Child.Name) // Order by patient name
                    .ToList();

                if (!schedules.Any())
                    return NotFound("No vaccines administered today");

                using (MemoryStream ms = new MemoryStream())
                {
                    Document document = new Document(PageSize.A4, 25, 25, 30, 30);
                    PdfWriter writer = PdfWriter.GetInstance(document, ms);
                    document.Open();

                    // Header setup
                    Font titleFont = FontFactory.GetFont(FontFactory.HELVETICA_BOLD, 16);
                    Font headerFont = FontFactory.GetFont(FontFactory.HELVETICA_BOLD, 10);
                    Font normalFont = FontFactory.GetFont(FontFactory.HELVETICA, 9);

                    Paragraph title = new Paragraph("Daily Vaccine Sales Report", titleFont);
                    title.Alignment = Element.ALIGN_CENTER;
                    title.SpacingAfter = 20f;
                    document.Add(title);

                    // Create table
                    PdfPTable table = new PdfPTable(6);
                    table.WidthPercentage = 100;
                    table.SetWidths(new float[] { 1.5f, 2f, 1.5f, 1.2f, 1.2f, 1.2f });

                    // Add headers
                    string[] headers = { "Patient", "Vaccines", "Purchase Value", "Sale Value", "Profit", "Consultation" };
                    foreach (string header in headers)
                    {
                        var cell = new PdfPCell(new Phrase(header, headerFont))
                        {
                            // BackgroundColor = BaseColor.LIGHT_GRAY,
                            HorizontalAlignment = Element.ALIGN_CENTER,
                            Padding = 5
                        };
                        table.AddCell(cell);
                    }

                    string currentPatient = "";
                    int index = 1;
                    decimal totalPurchase = 0;
                    decimal totalSale = 0;
                    decimal totalProfit = 0;

                    foreach (var schedule in schedules)
                    {
                        var brandAmount = schedule.Brand?.BrandAmounts?
                            .FirstOrDefault(ba => ba.DoctorId == doctorId);
                        // BrandAmount.PurchasedAmt was removed — it was always written as 0, so
                        // this was always 0 in practice; preserved as a literal. This report's
                        // purchase/profit math has been silently wrong since PurchasedAmt was
                        // never populated — fixing that is a separate, later task.
                        decimal purchaseAmount = 0;
                        decimal saleAmount = brandAmount?.SalePrice ?? 0;
                        decimal profit = saleAmount - purchaseAmount;
                        decimal consultation = 0;

                        totalPurchase += purchaseAmount;
                        totalSale += saleAmount;
                        totalProfit += profit;

                        // Add row
                        // table.AddCell(new PdfPCell(new Phrase(index++.ToString(), normalFont))
                        // { HorizontalAlignment = Element.ALIGN_CENTER });

                        // Only show patient name if it's different from the previous row
                        if (currentPatient != schedule.Child.Name)
                        {
                            currentPatient = schedule.Child.Name;
                            table.AddCell(new PdfPCell(new Phrase(currentPatient, normalFont))
                            { HorizontalAlignment = Element.ALIGN_LEFT });
                        }
                        else
                        {
                            table.AddCell(new PdfPCell(new Phrase("", normalFont))
                            { HorizontalAlignment = Element.ALIGN_CENTER });
                        }

                        // table.AddCell(new PdfPCell(new Phrase(schedule.Dose.Vaccine.Name, normalFont))
                        // { HorizontalAlignment = Element.ALIGN_LEFT });

                        table.AddCell(new PdfPCell(new Phrase(schedule.Brand?.Name ?? "", normalFont))
                        { HorizontalAlignment = Element.ALIGN_LEFT });

                        table.AddCell(new PdfPCell(new Phrase($"₹{purchaseAmount:N0}", normalFont))
                        { HorizontalAlignment = Element.ALIGN_RIGHT });

                        table.AddCell(new PdfPCell(new Phrase($"₹{saleAmount:N0}", normalFont))
                        { HorizontalAlignment = Element.ALIGN_RIGHT });

                        table.AddCell(new PdfPCell(new Phrase($"₹{profit:N0}", normalFont))
                        { HorizontalAlignment = Element.ALIGN_RIGHT });

                        table.AddCell(new PdfPCell(new Phrase($"₹{consultation:N0}", normalFont))
                        { HorizontalAlignment = Element.ALIGN_RIGHT });
                    }

                    // Add totals row
                    var totalCell = new PdfPCell(new Phrase("Totals", headerFont))
                    {
                        Colspan = 4,
                        HorizontalAlignment = Element.ALIGN_RIGHT,
                        // BackgroundColor = BaseColor.LIGHT_GRAY
                    };
                    table.AddCell(totalCell);

                    table.AddCell(new PdfPCell(new Phrase($"₹{totalPurchase:N0}", headerFont))
                    { HorizontalAlignment = Element.ALIGN_RIGHT, });

                    table.AddCell(new PdfPCell(new Phrase($"₹{totalSale:N0}", headerFont))
                    { HorizontalAlignment = Element.ALIGN_RIGHT, });

                    table.AddCell(new PdfPCell(new Phrase($"₹{totalProfit:N0}", headerFont))
                    { HorizontalAlignment = Element.ALIGN_RIGHT, });

                    table.AddCell(new PdfPCell(new Phrase($"₹{totalProfit:N0}", headerFont))
                    { HorizontalAlignment = Element.ALIGN_RIGHT, });

                    document.Add(table);

                    // Add summary
                    Paragraph summary = new Paragraph(
                        $"\nTotal Patients: {schedules.Select(s => s.Child.Name).Distinct().Count()}" +
                        $"\nTotal Vaccines: {schedules.Count}" +
                        $"\nTotal Purchase Value: {schedules.Count}" +
                        $"\nTotal Sale Value: ₹{totalSale:N0}" +
                        $"\nTotal Profit: ₹{totalProfit:N0}" +
                        $"\nTotal Consultation: ₹{totalPurchase:N0}" +
                        $"\nGrand total cash: ₹{totalSale:N0}",
                        headerFont);
                    summary.SpacingBefore = 20f;
                    document.Add(summary);

                    document.Close();
                    return File(ms.ToArray(), "application/pdf", $"DailySales_{today:yyyyMMdd}.pdf");
                }
            }
            catch (Exception ex)
            {
                return BadRequest($"Error generating PDF: {ex.Message}");
            }
        }

        private PdfPCell CreateCell(
            string text,
            string fontStyle,
            int colspan,
            string alignment,
            string description
        )
        {
            Font font =
                fontStyle == "bold"
                    ? FontFactory.GetFont(FontFactory.HELVETICA_BOLD, 10)
                    : FontFactory.GetFont(FontFactory.HELVETICA, 10);

            PdfPCell cell = new PdfPCell(new Phrase(text, font))
            {
                Colspan = colspan,
                Border = 0,
                HorizontalAlignment =
                    alignment == "left" ? Element.ALIGN_LEFT : Element.ALIGN_RIGHT,
                Padding = 5,
            };

            return cell;
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Schedule, "id")]
         public class PdfFooter : PdfPageEventHelper
        {
            public override void OnEndPage(PdfWriter writer, Document document)
            {
                DateTime pakistanTime = Pkt.NowWall();
                string dateTimeStamp = pakistanTime.ToString("yyyy-MM-dd hh:mm tt");
                Font footerFont = FontFactory.GetFont(FontFactory.HELVETICA, 8);
                PdfPTable footerTable = new PdfPTable(1);
                footerTable.TotalWidth =document.PageSize.Width - document.LeftMargin - document.RightMargin;
                footerTable.DefaultCell.Border = Rectangle.NO_BORDER;
                footerTable.DefaultCell.HorizontalAlignment = Element.ALIGN_CENTER;
                footerTable.AddCell(new Phrase($"Printed on: {dateTimeStamp}", footerFont));
                footerTable.WriteSelectedRows(0,-1,document.LeftMargin,document.BottomMargin - 10,writer.DirectContent);
            }
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Clinic, "clinicId")]
        [HttpGet("clinic-report-pdf/{clinicId}")]
        public IActionResult GenerateClinicReportPdf(long clinicId,[FromQuery] string fromDate,[FromQuery] string toDate)
        {
            try
            {
                var parsedFromDate = DateTime.Parse(fromDate);
                var parsedToDate = DateTime.Parse(toDate);
                var clinic = _db
                    .Clinics.Include(c => c.Doctor)
                    .FirstOrDefault(c => c.Id == clinicId);

                if (clinic == null)
                {
                    return NotFound("Clinic not found.");
                }

                var doctorName = clinic.Doctor?.DisplayName ?? "Unknown Doctor";
                var additionalInfo = clinic.Doctor?.AdditionalInfo ?? "No additional info";
                var clinicName = clinic.Name ?? "Unknown Clinic";
                var monogramImage = clinic.MonogramImage ?? "default-monogram.png";
                var address = clinic.Address ?? "Unknown Address";
                var phoneNumber = clinic.PhoneNumber ?? "Unknown Phone Number";

                var nextDay = parsedToDate.Date.AddDays(1);

                var rawSchedules = _db.Schedules
                    .Where(s =>
                        s.Child.ClinicId == clinicId
                        && s.GivenDate.HasValue
                        && s.GivenDate.Value >= parsedFromDate.Date
                        && s.GivenDate.Value < nextDay
                        && s.IsDone == true
                    )
                    .Select(s => new
                    {
                        Id = s.Child.Id,
                        Name = s.Child.Name,
                        ChildId = s.ChildId,
                        s.DoseId,
                        VaccineName = s.Dose.Vaccine.Name,
                        DoseName = s.Dose.Name,
                        GivenDate = s.GivenDate.Value,
                        DoctorName = s.Child.Clinic.Doctor.DisplayName,
                        BrandName = s.Brand.Name ?? "Unknown Brand",
                    })
                    .OrderBy(s => s.GivenDate)
                    .ToList();

                // Query direct sales early so we can check before returning NotFound
                var directSales = _db.DirectSales
                    .Where(ds =>
                        ds.ClinicId == clinicId
                        && ds.SaleDate >= parsedFromDate.Date
                        && ds.SaleDate < nextDay
                    )
                    .Select(ds => new
                    {
                        ds.SaleDate,
                        ClientName = ds.ClientName ?? "Direct Sale",
                        BrandName = ds.Brand.Name ?? "Unknown",
                        ds.Quantity,
                        ds.TotalSaleValue,
                    })
                    .OrderBy(ds => ds.SaleDate)
                    .ToList();

                if (!rawSchedules.Any() && !directSales.Any())
                {
                    return NotFound("No data found for the specified clinic and date range.");
                }

                var childIds = rawSchedules.Select(s => s.ChildId).Distinct().ToList();
                var doseIds = rawSchedules.Select(s => s.DoseId).Distinct().ToList();

                var invoiceMap = _db.Invoices
                    .Where(i =>
                        childIds.Contains(i.ChildId)
                        && i.ClinicId == clinicId
                        && doseIds.Contains(i.DoseId)
                    )
                    .Select(i => new { i.InvoiceId, i.ChildId, i.DoseId, i.Amount })
                    .ToList()
                    .GroupBy(i => (i.ChildId, i.DoseId))
                    .ToDictionary(g => g.Key, g => g.First());

                var invoiceIds = invoiceMap.Values.Select(i => i.InvoiceId).ToList();

                var feeMap = _db.Fee
                    .Where(f => invoiceIds.Contains(f.InvoiceId))
                    .Select(f => new { f.InvoiceId, f.Amount })
                    .ToList()
                    .ToDictionary(f => f.InvoiceId, f => (decimal)f.Amount);

                var schedules = rawSchedules.Select(s =>
                {
                    invoiceMap.TryGetValue((s.ChildId, s.DoseId), out var invoice);
                    var feeAmt = invoice != null && feeMap.TryGetValue(invoice.InvoiceId, out var fa) ? fa : 0m;
                    return new
                    {
                        s.Id,
                        s.Name,
                        s.DoseId,
                        s.VaccineName,
                        s.DoseName,
                        s.GivenDate,
                        s.DoctorName,
                        InvoicePrice = invoice?.Amount ?? 0m,
                        ConsultationFee = feeAmt,
                        s.BrandName,
                    };
                }).ToList();

                var groupedSchedules = schedules
                    .GroupBy(s => new { s.Id, s.Name })
                    .Select(patientGroup => new
                    {
                        Patient = patientGroup.Key,
                        Dates = patientGroup.GroupBy(s => s.GivenDate.Date),
                    });

                using (MemoryStream ms = new MemoryStream())
                {
                    Document document = new Document(PageSize.A4, 25, 25, 30, 30);
                    PdfWriter writer = PdfWriter.GetInstance(document, ms);
                    writer.PageEvent = new PdfFooter();
                    document.Open();
                    PdfPTable upperTable = new PdfPTable(2);
                    float[] upperTableWidths = new float[] { 350f, 160f };
                    upperTable.HorizontalAlignment = 0;
                    upperTable.TotalWidth = 510f;
                    upperTable.LockedWidth = true;
                    upperTable.SetWidths(upperTableWidths);
                    Font boldFont = FontFactory.GetFont(FontFactory.HELVETICA_BOLD, 10);
                    Font regularFont = FontFactory.GetFont(FontFactory.HELVETICA, 10);
                    Phrase phrase = new Phrase();
                    phrase.Add(new Chunk(doctorName + "\n", boldFont));
                    phrase.Add(new Chunk(additionalInfo + "\n", regularFont));
                    phrase.Add(new Chunk(clinicName + "\n", boldFont));
                    phrase.Add(new Chunk(address + "\n", regularFont));
                    phrase.Add(new Chunk(phoneNumber, regularFont));

                    // Create the cell
                    PdfPCell leftCell = new PdfPCell(phrase)
                    {
                        Border = 0,
                        HorizontalAlignment = Element.ALIGN_LEFT,
                        Padding = 5,
                    };

                    upperTable.AddCell(leftCell);

                    var logoPath = Path.Combine(_host.ContentRootPath, monogramImage);
                    PdfPCell imageCell = new PdfPCell(new Phrase(""))
                    {
                        Border = 0,
                        FixedHeight = 50f,
                        HorizontalAlignment = Element.ALIGN_RIGHT,
                    };
                    if (System.IO.File.Exists(logoPath))
                    {
                        var img = Image.GetInstance(logoPath);
                        img.ScaleAbsolute(160f, 50f);
                        imageCell = new PdfPCell(img, false)
                        {
                            Border = 0,
                            FixedHeight = 50f,
                            HorizontalAlignment = Element.ALIGN_RIGHT,
                        };
                    }
                    upperTable.AddCell(imageCell);

                    document.Add(upperTable);

                    Font headerFont = FontFactory.GetFont(FontFactory.HELVETICA_BOLD, 10);
                    Font normalFont = FontFactory.GetFont(FontFactory.HELVETICA, 9);

                    Paragraph titletext = new Paragraph(
                        $"Sales Report",
                        headerFont
                    );
                    titletext.Alignment = Element.ALIGN_CENTER;
                    document.Add(titletext);

                    Paragraph dateRange = new Paragraph(
                        $"FROM {parsedFromDate:dd-MM-yyyy} TO {parsedToDate:dd-MM-yyyy}",
                        normalFont
                    );
                    dateRange.Alignment = Element.ALIGN_CENTER;
                    dateRange.SpacingAfter = 10f;
                    document.Add(dateRange);

                    PdfPTable table = new PdfPTable(6);
                    table.WidthPercentage = 100;
                    table.SetWidths(new float[] { 1.5f, 2f, 2f, 2f, 1.5f, 2f });

                    string[] headers ={"Date","Patient","Consultation Fee","Item","Quantity","Price",};
                    foreach (string header in headers)
                    {
                        var cell = new PdfPCell(new Phrase(header, headerFont))
                        {
                            HorizontalAlignment = Element.ALIGN_CENTER,
                            Padding = 6,
                            BackgroundColor = BaseColor.LightGray,
                        };
                        table.AddCell(cell);
                    }

                    decimal grandTotalConsultationFee = 0;

                    foreach (var patientGroup in groupedSchedules)
                    {
                        decimal totalConsultationForPatient = patientGroup
                            .Dates.SelectMany(d => d)
                            .GroupBy(s => s.ConsultationFee) // Group by ConsultationFee to ensure it's added only once per invoice
                            .Select(g => g.Key) // Get unique ConsultationFee values
                            .Sum();

                        grandTotalConsultationFee += totalConsultationForPatient;

                        decimal totalPriceForPatient = patientGroup.Dates.Sum(d =>
                            d.Sum(s => s.InvoicePrice)
                        );

                        decimal totalPrice = totalPriceForPatient + totalConsultationForPatient;

                        foreach (var dateGroup in patientGroup.Dates)
                        {
                            bool isFirstRowForDate = true;
                            foreach (var schedule in dateGroup)
                            {
                                if (isFirstRowForDate)
                                {
                                    table.AddCell(
                                        new PdfPCell(
                                            new Phrase(
                                                schedule.GivenDate.ToString("dd-MM-yyyy"),
                                                normalFont
                                            )
                                        )
                                        {
                                            HorizontalAlignment = Element.ALIGN_LEFT,
                                        }
                                    );
                                    table.AddCell(
                                        new PdfPCell(
                                            new Phrase(
                                                patientGroup.Patient.Name ?? "Unknown Patient",
                                                headerFont
                                            )
                                        )
                                        {
                                            HorizontalAlignment = Element.ALIGN_LEFT,
                                        }
                                    );
                                    table.AddCell(
                                        new PdfPCell(
                                            new Phrase(
                                                $"₹{schedule.ConsultationFee:N2}",
                                                normalFont
                                            )
                                        )
                                        {
                                            HorizontalAlignment = Element.ALIGN_RIGHT,
                                        }
                                    );

                                    isFirstRowForDate = false;
                                }
                                else
                                {
                                    table.AddCell(
                                        new PdfPCell(new Phrase("", normalFont))
                                        {
                                            HorizontalAlignment = Element.ALIGN_LEFT,
                                        }
                                    );
                                    table.AddCell(
                                        new PdfPCell(new Phrase("", normalFont))
                                        {
                                            HorizontalAlignment = Element.ALIGN_LEFT,
                                        }
                                    );
                                    table.AddCell(
                                        new PdfPCell(new Phrase("", normalFont))
                                        {
                                            HorizontalAlignment = Element.ALIGN_LEFT,
                                        }
                                    );
                                }

                                table.AddCell(
                                    new PdfPCell(
                                        new Phrase(
                                            schedule.BrandName ?? "Unknown Vaccine",
                                            normalFont
                                        )
                                    )
                                    {
                                        HorizontalAlignment = Element.ALIGN_LEFT,
                                    }
                                );
                                table.AddCell(
                                    new PdfPCell(new Phrase("1", normalFont))
                                    {
                                        HorizontalAlignment = Element.ALIGN_RIGHT,
                                    }
                                );
                                table.AddCell(
                                    new PdfPCell(
                                        new Phrase($"₹{schedule.InvoicePrice:N2}", normalFont)
                                    )
                                    {
                                        HorizontalAlignment = Element.ALIGN_RIGHT,
                                    }
                                );
                            }
                        }

                        var totalCell = new PdfPCell(
                            new Phrase(
                                $"Total for {patientGroup.Patient.Name}: ₹{totalPrice:N2}",
                                headerFont
                            )
                        )
                        {
                            Colspan = 6,
                            HorizontalAlignment = Element.ALIGN_RIGHT,
                            Padding = 6,
                        };
                        table.AddCell(totalCell);
                    }


                    // Direct sale rows
                    decimal totalDirectSalesValue = 0m;
                    if (directSales.Any())
                    {
                        var directSalesByDate = directSales.GroupBy(ds => ds.SaleDate.Date);
                        foreach (var dateGroup in directSalesByDate)
                        {
                            bool isFirstInDate = true;
                            foreach (var ds in dateGroup)
                            {
                                if (isFirstInDate)
                                {
                                    table.AddCell(new PdfPCell(new Phrase(ds.SaleDate.ToString("dd-MM-yyyy"), normalFont)) { HorizontalAlignment = Element.ALIGN_LEFT });
                                    table.AddCell(new PdfPCell(new Phrase("Direct Sale", headerFont)) { HorizontalAlignment = Element.ALIGN_LEFT });
                                    table.AddCell(new PdfPCell(new Phrase("", normalFont)) { HorizontalAlignment = Element.ALIGN_RIGHT });
                                    isFirstInDate = false;
                                }
                                else
                                {
                                    table.AddCell(new PdfPCell(new Phrase("", normalFont)) { HorizontalAlignment = Element.ALIGN_LEFT });
                                    table.AddCell(new PdfPCell(new Phrase("", normalFont)) { HorizontalAlignment = Element.ALIGN_LEFT });
                                    table.AddCell(new PdfPCell(new Phrase("", normalFont)) { HorizontalAlignment = Element.ALIGN_RIGHT });
                                }
                                table.AddCell(new PdfPCell(new Phrase(ds.BrandName, normalFont)) { HorizontalAlignment = Element.ALIGN_LEFT });
                                table.AddCell(new PdfPCell(new Phrase(ds.Quantity.ToString(), normalFont)) { HorizontalAlignment = Element.ALIGN_RIGHT });
                                table.AddCell(new PdfPCell(new Phrase($"₹{ds.TotalSaleValue:N2}", normalFont)) { HorizontalAlignment = Element.ALIGN_RIGHT });
                            }

                            decimal dateTotalSales = dateGroup.Sum(ds => ds.TotalSaleValue);
                            totalDirectSalesValue += dateTotalSales;
                            table.AddCell(new PdfPCell(new Phrase($"Total for Direct Sales ({dateGroup.Key:dd-MM-yyyy}): ₹{dateTotalSales:N2}", headerFont))
                            {
                                Colspan = 6,
                                HorizontalAlignment = Element.ALIGN_RIGHT,
                                Padding = 6,
                            });
                        }
                    }

                    document.Add(table);

                    decimal totalItemsPrice = schedules.Sum(s => s.InvoicePrice) + totalDirectSalesValue;
                    Paragraph summary = new Paragraph(
                        $"\nTotal Patients: {groupedSchedules.Count()}"
                            + $"\nTotal Vaccination Fee: ₹{grandTotalConsultationFee:N2}"
                            + $"\nTotal Items Price: ₹{totalItemsPrice:N2}"
                            + $"\nTotal Direct Sales: ₹{totalDirectSalesValue:N2}"
                            + $"\nGrand Total Cash: ₹{totalItemsPrice + grandTotalConsultationFee:N2}",
                        headerFont
                    );
                    summary.SpacingBefore = 20f;
                    document.Add(summary);

                    document.Close();
                    return File(
                        ms.ToArray(),
                        "application/pdf",
                        ReportFileName.Build("SalesReport", clinicName)
                    );
                }
            }
            catch (Exception ex)
            {
                return BadRequest($"Error generating PDF: {ex.Message}");
            }
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [HttpGet("pa-collection-tasks/{paId}")]
        public IActionResult GetPaCollectionTasks(long paId)
        {
            var tasks = _db.Schedules
                .Include(s => s.Child)
                .Include(s => s.Dose).ThenInclude(d => d.Vaccine)
                .Include(s => s.Brand)
                .Where(s => s.PaymentCollectorPaId == paId
                         && s.IsDone == true
                         && s.IsPaymentCollected == false)
                .OrderBy(s => s.GivenDate)
                .ToList();
            var dtos = _mapper.Map<List<ScheduleDTO>>(tasks);
            return Ok(new Response<List<ScheduleDTO>>(true, "OK", dtos));
        }

        // Growth gate at payment-mode time. When a PA records payment on a given dose of a regular-
        // schedule child, at least one of weight / height / OFC (OFC only under 2 years) must already be
        // saved (or arrive in this request), or the PA must tick "Not measured". No range checks (the
        // owner supplies age-based ranges later). Doctors/Managers, non-regular children and disease rows are
        // exempt. Returns an error message to hand back, or null when payment may proceed.
        // Mutates `schedule` (growth values / GrowthNotMeasured) but does not save — caller saves.
        private string? ApplyGrowthGate(Schedule schedule, ScheduleDTO dto)
        {
            if (!schedule.IsDone || schedule.IsDisease == true) return null;

            long? paId = null;
            var tok = AuthContext.Current;
            if (tok != null)
            {
                if (tok.Role != "PA") return null;
                paId = tok.PaId;
            }
            else if (dto.CallerUserId.HasValue)
            {
                paId = _db.PersonalAssistant.Where(p => p.UserId == dto.CallerUserId.Value)
                    .Select(p => (long?)p.Id).FirstOrDefault();
            }
            if (!paId.HasValue) return null;

            var childType = _db.Childs.Where(c => c.Id == schedule.ChildId).Select(c => c.Type).FirstOrDefault();
            if (!string.Equals(childType, "regular", StringComparison.OrdinalIgnoreCase)) return null;

            if (dto.GrowthNotMeasured)
            {
                if (!schedule.GrowthNotMeasured)
                {
                    var pa = _db.PersonalAssistant.Where(p => p.Id == paId.Value)
                        .Select(p => new { p.DoctorId }).FirstOrDefault();
                    _db.PaActivityLogs.Add(new PaActivityLog
                    {
                        PaId = paId.Value,
                        DoctorId = pa?.DoctorId ?? 0,
                        PatientId = schedule.ChildId,
                        ActionCode = GrowthRules.NotMeasuredActionCode,
                        Description = $"Growth marked Not measured for patient {schedule.ChildId} (schedule {schedule.Id})",
                        Notes = "",
                        IsReversal = false,
                        ActionDate = DateTime.UtcNow
                    });
                }
                schedule.GrowthNotMeasured = true;
                return null;
            }

            var givenOn = schedule.GivenDate ?? Pkt.Today();
            var childDob = _db.Childs.Where(c => c.Id == schedule.ChildId).Select(c => c.DOB).FirstOrDefault();
            // OFC is unfillable from the child's 2nd birthday: drop it so it is neither required nor saved.
            if (dto.Circle > 0 && !GrowthRules.OfcAllowed(childDob, givenOn)) dto.Circle = null;

            var weight = dto.Weight > 0 ? dto.Weight : schedule.Weight;
            var height = dto.Height > 0 ? dto.Height : schedule.Height;
            var circle = dto.Circle > 0 ? dto.Circle : schedule.Circle;
            if (!GrowthRules.HasGrowth(weight, height, circle, childDob, givenOn))
                return "Record at least one of weight, height or OFC, or mark Not measured before recording payment.";

            var entered = dto.Weight > 0 || dto.Height > 0 || dto.Circle > 0;
            if (dto.Weight > 0) schedule.Weight = dto.Weight;
            if (dto.Height > 0) schedule.Height = dto.Height;
            if (dto.Circle > 0) schedule.Circle = dto.Circle;
            schedule.GrowthNotMeasured = false;
            if (entered)
                UpsertFollowUpVitalsForToday(schedule, dto, (schedule.GivenDate ?? DateTime.UtcNow).Date);
            return null;
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Schedule, "id")]
        [HttpPatch("{id}/mark-payment-collected")]
        public IActionResult MarkPaymentCollected(long id, [FromBody] ScheduleDTO dto)
        {
            if (!VerifyCaller(dto.CallerUserId, dto.SecurityStamp))
                return Ok(new Response<ScheduleDTO>(false, "Not authorised.", null));

            var schedule = _db.Schedules.FirstOrDefault(s => s.Id == id);
            if (schedule == null) return Ok(new Response<ScheduleDTO>(false, "Not found", null));
            if (schedule.PaymentCollectorPaId == null)
                return Ok(new Response<ScheduleDTO>(false, "No PA assigned for this payment.", null));
            var allowed = new[] { "Cash", "Online" };
            if (dto.PaymentMode != null && !allowed.Contains(dto.PaymentMode))
                return Ok(new Response<ScheduleDTO>(false, "Invalid payment mode.", null));

            if (ModeLockedAfterConfirm(schedule, dto.PaymentMode))
                return Ok(new Response<ScheduleDTO>(false, "The doctor already confirmed this payment, so its mode cannot change.", null));

            var growthErr = ApplyGrowthGate(schedule, dto);
            if (growthErr != null) return Ok(new Response<ScheduleDTO>(false, growthErr, null));

            schedule.IsPaymentCollected = true;
            schedule.PaymentMode = dto.PaymentMode ?? schedule.PaymentMode;
            if (dto.Weight > 0) schedule.Weight = dto.Weight;
            if (dto.Height > 0) schedule.Height = dto.Height;
            if (dto.Circle > 0) schedule.Circle = dto.Circle;
            SyncInvoicePaymentMode(schedule);
            AuditPayment(schedule, dto);
            _db.SaveChanges();
            return Ok(new Response<ScheduleDTO>(true, "Payment marked as collected.", null));
        }

        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Schedule, "id")]
        [HttpPatch("{id}/record-payment-mode")]
        public IActionResult RecordPaymentMode(long id, [FromBody] ScheduleDTO dto)
        {
            if (!VerifyCaller(dto.CallerUserId, dto.SecurityStamp))
                return Ok(new Response<ScheduleDTO>(false, "Not authorised.", null));

            var schedule = _db.Schedules.FirstOrDefault(s => s.Id == id);
            if (schedule == null) return Ok(new Response<ScheduleDTO>(false, "Not found", null));
            var allowed = new[] { "Cash", "Online" };
            if (dto.PaymentMode != null && !allowed.Contains(dto.PaymentMode))
                return Ok(new Response<ScheduleDTO>(false, "Invalid payment mode.", null));

            if (ModeLockedAfterConfirm(schedule, dto.PaymentMode))
                return Ok(new Response<ScheduleDTO>(false, "The doctor already confirmed this payment, so its mode cannot change.", null));

            var growthErr = ApplyGrowthGate(schedule, dto);
            if (growthErr != null) return Ok(new Response<ScheduleDTO>(false, growthErr, null));

            schedule.PaymentMode = dto.PaymentMode ?? schedule.PaymentMode;
            schedule.OnlineService = dto.OnlineService ?? schedule.OnlineService;
            schedule.IsPaymentCollected = true;
            SyncInvoicePaymentMode(schedule);
            AuditPayment(schedule, dto);
            _db.SaveChanges();
            return Ok(new Response<ScheduleDTO>(true, "Payment recorded.", null));
        }

        // PATCH /api/Schedule/{id}/correct-batch
        // §6.3a — label-only correction of a GIVEN dose's batch/expiry/manufacturer. Used to fill
        // in a give-at-zero dose's blank batch later, or fix a typo'd lot. Moves NO stock and
        // writes NO stock-moving ledger row — only an audit BatchCorrection row (who/when/new).
        // The certificate snapshot (Schedule.Lot/Expiry/Manufacturer) is what's edited; StockId
        // is untouched. Permitted for doctor + PA.
        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Schedule, "id")]
        [HttpPatch("{id}/correct-batch")]
        public IActionResult CorrectBatch(long id, [FromBody] ScheduleDTO dto)
        {
            var schedule = _db.Schedules
                .Include(s => s.Child)
                .FirstOrDefault(s => s.Id == id);
            if (schedule == null)
                return Ok(new Response<ScheduleDTO>(false, "Schedule not found.", null));
            if (!schedule.IsDone)
                return Ok(new Response<ScheduleDTO>(false, "Batch details can only be corrected on a given dose.", null));
            if (!schedule.BrandId.HasValue)
                return Ok(new Response<ScheduleDTO>(false, "This dose was recorded as OHF (no brand); it has no batch to correct.", null));

            var newLot = (dto.Lot ?? "").Trim();
            var newManufacturer = (dto.Manufacturer ?? "").Trim();
            var newExpiry = dto.Expiry;

            // Label-only edit of the certificate snapshot — StockId and all stock counters untouched.
            schedule.Lot = newLot;
            schedule.Manufacturer = newManufacturer;
            schedule.Expiry = newExpiry;

            // Audit row (no stock movement). Best-effort clinic resolution; a give always has a child.
            var childClinicId = schedule.Child != null ? schedule.Child.ClinicId : 0;
            var clinicId = ResolveClinicIdForStock(dto.DoctorId, childClinicId, dto.PaId);
            var eventDate = schedule.GivenDate ?? Pkt.Today();
            _inventory.LogBatchCorrection(dto.DoctorId, clinicId, schedule.BrandId.Value,
                schedule.StockId, newLot, newExpiry, schedule.Id, eventDate, dto.CorrectByPaId);

            _db.SaveChanges();
            return Ok(new Response<ScheduleDTO>(true, "Batch details corrected.", null));
        }

        // Audit "payment recorded" (mode, online service, this dose's amount) on the dose's assignment.
        private void AuditPayment(Schedule schedule, ScheduleDTO dto)
        {
            var actor = AssignmentAudit.Actor(dto.PaId, dto.ManagerId, dto.DoctorId);
            var mode = schedule.PaymentMode ?? "";
            if (mode == "Online" && !string.IsNullOrEmpty(schedule.OnlineService)) mode += " (" + schedule.OnlineService + ")";
            var amount = schedule.Amount ?? 0;
            FinancialAudit.Stamp(_db, "PaymentRecord", doctorId: dto.DoctorId, childId: schedule.ChildId, scheduleId: schedule.Id,
                invoiceSubmissionId: schedule.InvoiceSubmissionId, amount: amount, claimedPaId: dto.PaId,
                detail: new { mode = schedule.PaymentMode, onlineService = schedule.OnlineService, collectorPaId = schedule.PaymentCollectorPaId });
            AssignmentAudit.AddForDoses(_db, "PaymentRecorded", new[] { schedule },
                "payment recorded: " + mode + (amount > 0 ? ", " + amount.ToString("0") : ""),
                actor.Type, actor.Id, new { mode = schedule.PaymentMode, amount });
        }

        // Online payment screenshots (spec 6.1): once the doctor confirmed the invoice, the payment mode is final.
        private bool ModeLockedAfterConfirm(Schedule schedule, string? newMode)
        {
            if (string.IsNullOrEmpty(newMode) || newMode == schedule.PaymentMode) return false;
            if (!schedule.InvoiceSubmissionId.HasValue) return false;
            return _db.InvoiceSubmissions.Any(i => i.Id == schedule.InvoiceSubmissionId.Value && i.IsConfirmedByDoctor);
        }

        // Keeps InvoiceSubmission.PaymentMode in sync with the schedule's actual
        // recorded mode, so the Doctor's reconciliation page reflects what was
        // really collected (invoice creation leaves PaymentMode null until then).
        private void SyncInvoicePaymentMode(Schedule schedule)
        {
            if (!schedule.GivenDate.HasValue) return;
            var relatedInvoice = _db.InvoiceSubmissions
                .Where(x => x.ChildId == schedule.ChildId
                         && x.InvoiceDate.Date == schedule.GivenDate.Value.Date
                         && x.InvoiceStatus != "Cancelled"
                         && x.InvoiceStatus != "UngiveReversal")
                .OrderByDescending(x => x.Id)
                .FirstOrDefault();
            if (relatedInvoice != null)
                relatedInvoice.PaymentMode = schedule.PaymentMode;
        }

        // PATCH /api/Schedule/{id}/verify-payment?doctorId=X
        // Doctor verifies a payment (cash or online). Sets IsPaymentApproved + audit trail.
        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Schedule, "id")]
        [Owns(OwnerKind.Doctor, "doctorId")]
        [HttpPatch("{id}/verify-payment")]
        public IActionResult VerifyPayment(long id, [FromQuery] long doctorId)
        {
            var schedule = _db.Schedules.FirstOrDefault(s => s.Id == id);
            if (schedule == null)
                return Ok(new { IsSuccess = false, Message = "Schedule not found." });
            if (schedule.IsPaymentApproved)
                return Ok(new { IsSuccess = false, Message = "Payment already verified." });

            schedule.IsPaymentApproved = true;
            schedule.IsPAApprove = true;
            schedule.PaymentApprovedAt = DateTime.UtcNow;
            schedule.PaymentApprovedByDoctorId = doctorId;
            AssignmentAudit.AddForDoses(_db, "PaymentVerified", new[] { schedule }, "payment verified", "DOCTOR", doctorId);
            _db.SaveChanges();
            return Ok(new { IsSuccess = true, Message = "Payment verified." });
        }

        // Closes (cash-confirmed + completed) every OPEN assignment that owns this invoice and is
        // fully settled. Owners are resolved through the pin table (and the assignment's invoice
        // hint), never "the child's newest open assignment": confirming invoice A must not close
        // the sibling assignment for group B. An assignment is settled when every one of its
        // pinned GIVEN doses with an amount is on a doctor-confirmed invoice (this one counts).
        // Returns the assignments closed. Caller saves.
        private List<PAAssignment> CloseSettledOwnersOfInvoice(InvoiceSubmission inv)
        {
            var closed = new List<PAAssignment>();
            var owners = AssignmentResolver.OwnersOfInvoice(_db, inv.Id)
                .Where(a => !a.IsCashConfirmedByDoctor).ToList();
            if (owners.Count == 0)
            {
                // Sync-gap self-heal (2026-09-18 stuck-assignment class) kept, but exact: the open
                // assignment pinning a dose of this invoice's own group.
                var invDoses = _db.Schedules.Where(x => x.InvoiceSubmissionId == inv.Id).ToList();
                owners = AssignmentResolver.OpenOwnersOfDoses(_db, inv.ChildId, invDoses);
            }
            foreach (var a in owners)
            {
                var pinnedDoses = (from l in _db.PAAssignmentSchedules
                                   join sc in _db.Schedules on l.ScheduleId equals sc.Id
                                   where l.AssignmentId == a.Id
                                   select sc).ToList();
                var settled = pinnedDoses
                    .Where(x => x.IsDone && (x.Amount ?? 0) > 0)
                    .All(x => x.InvoiceSubmissionId == inv.Id
                              || (x.InvoiceSubmissionId.HasValue
                                  && _db.InvoiceSubmissions.Any(i => i.Id == x.InvoiceSubmissionId.Value && i.IsConfirmedByDoctor)));
                if (!settled) continue;
                a.IsCashConfirmedByDoctor = true;
                a.CashConfirmedAt = DateTime.UtcNow;
                if (!a.IsCompleted)
                {
                    a.IsCompleted = true;
                    a.CompletedAt = DateTime.UtcNow;
                }
                if (!a.InvoiceSubmissionId.HasValue)
                    a.InvoiceSubmissionId = inv.Id;
                _db.Entry(a).State = EntityState.Modified;
                closed.Add(a);
            }
            return closed;
        }

        // PATCH /api/Schedule/confirm-invoice/{id}?doctorId=X&callerUserId=Y&securityStamp=Z
        // Doctor confirms receipt of a full invoice (InvoiceSubmission row). This is the
        // cash-handover-confirmed moment: also stamps the linked PAAssignment (if any) so
        // PA Assignment Tracking can drop it out of Active immediately, regardless of how
        // old the assignment is or whether the PA's own IsCompleted flag is set.
        //
        // Also marks the assignment IsCompleted — the doctor confirming cash received is a
        // stronger, unambiguous "this is done" signal than waiting on the PA to separately
        // tap Done, and previously nothing here ever closed the assignment: live audit found
        // 20+ of one PA's "Pending" assignments were fully given AND fully paid, some 60+
        // days old, sitting open forever because GetByPA's own !IsCompleted filter had
        // nothing to trigger it. IsCompleted also feeds EnsurePAAssignment's dedup check —
        // closing settled assignments here keeps that check from reusing a stale one for an
        // unrelated later visit.
        [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
        [Owns(OwnerKind.Doctor, "doctorId")]
        [HttpPatch("confirm-invoice/{id}")]
        public IActionResult ConfirmInvoice(long id, [FromQuery] long doctorId, [FromQuery] long? callerUserId, [FromQuery] string? securityStamp, [FromQuery] decimal? bankAmount = null)
        {
            if (!VerifyCaller(callerUserId, securityStamp))
                return Ok(new { IsSuccess = false, Message = "Not authorised to confirm this invoice." });

            var inv = _db.InvoiceSubmissions.FirstOrDefault(i => i.Id == id);
            if (inv == null)
                return Ok(new { IsSuccess = false, Message = "Invoice not found." });
            if (inv.DoctorId != doctorId)
                return Ok(new { IsSuccess = false, Message = "Not authorised to confirm this invoice." });

            if (inv.IsConfirmedByDoctor)
            {
                // Already confirmed — but if the linked assignment never actually synced (the
                // exact stuck-assignment bug), self-heal it here instead of just erroring, so a
                // doctor re-hitting Confirm on an already-confirmed row can still unblock it.
                var healed = CloseSettledOwnersOfInvoice(inv);
                if (healed.Count > 0)
                {
                    _db.SaveChanges();
                    return Ok(new { IsSuccess = true, Message = "Invoice was already confirmed — assignment sync gap fixed.", ResponseData = new { HealedSyncGap = true } });
                }
                return Ok(new { IsSuccess = false, Message = "Invoice already confirmed." });
            }

            // A PA ungave a dose on this invoice and the doctor has not decided it, and the dose is still not given:
            // the invoice has no vaccine behind it, so it cannot be confirmed until that request is decided.
            if (UngiveReversalGuard.PendingUngiveLogIdsForInvoice(_db, inv.Id, inv.ChildId).Count > 0)
                return Ok(new { IsSuccess = false, Message = "A PA ungave a vaccine on this invoice and the request is still pending. Approve or reject it under Pending Reversal Approvals first." });

            // A given, paid dose of this visit is not linked to any invoice: confirming would close the visit
            // while that money has no invoice behind it. Re-download the invoice so it links first.
            if (UngiveReversalGuard.UnlinkedPaidDosesOfInvoiceOwners(_db, inv.Id).Count > 0)
                return Ok(new { IsSuccess = false, Message = "A given, paid vaccine of this visit is not linked to an invoice. Re-issue the invoice so it links, then confirm." });

            inv.IsConfirmedByDoctor = true;
            inv.ConfirmedAt = DateTime.UtcNow;
            // Online payments: "Amount you see in the bank app" from the Confirm box (spec D8). Bulk confirm sends none.
            if (bankAmount.HasValue && bankAmount.Value >= 0)
            {
                inv.BankAmount = Math.Round(bankAmount.Value, 2);
                inv.BankAmountByUserId = AuthContext.Current != null ? AuthContext.Current.UserId : callerUserId;
                inv.BankAmountAt = DateTime.UtcNow;
            }

            var confirmOwners = AssignmentResolver.OwnersOfInvoice(_db, inv.Id).Where(a => !a.IsCashConfirmedByDoctor).ToList();
            var closedNow = CloseSettledOwnersOfInvoice(inv);
            if (confirmOwners.Count == 0) confirmOwners = closedNow;
            FinancialAudit.Stamp(_db, "Confirm", doctorId: doctorId, clinicId: inv?.ClinicId, childId: inv?.ChildId,
                invoiceSubmissionId: inv?.Id, amount: inv?.TotalAmount, claimedPaId: inv?.PaId);
            var confirmActor = AssignmentAudit.ActorFromUser(_db, callerUserId, doctorId);
            foreach (var a in confirmOwners)
                AssignmentAudit.Add(_db, "Confirmed", a, confirmActor.Type, confirmActor.Type == "DOCTOR" ? a.DoctorId : confirmActor.Id,
                    "Invoice " + inv.Id + " confirmed, " + inv.TotalAmount.ToString("0")
                    + (closedNow.Any(c => c.Id == a.Id) ? ". Assignment closed." : ""),
                    null, new { invoiceId = inv.Id, amount = inv.TotalAmount });

            _db.SaveChanges();
            return Ok(new { IsSuccess = true, Message = "Invoice confirmed." });
        }
    }
}
