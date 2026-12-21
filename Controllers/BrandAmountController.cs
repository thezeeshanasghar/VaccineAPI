using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using VaccineAPI.Models;
using VaccineAPI.ModelDTO;

namespace VaccineAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [RolesOnly("DOCTOR", "PA", "MANAGER", "SUPERADMIN")]
    [Owns(OwnerKind.Doctor, "doctorId")]
    [Owns(OwnerKind.Clinic, "clinicId", "OnlineClinicId")]
    [Owns(OwnerKind.Child, "childId")]
    [Owns(OwnerKind.Pa, "paId")]
    public class BrandAmountController : ControllerBase
    {
        private readonly Context _db;

        public BrandAmountController(Context context)
        {
            _db = context;
        }

        [HttpGet]
        public async Task<Response<List<BrandAmountDTO>>> GetByDoctorClinic(
            [FromQuery] long doctorId,
            [FromQuery] long clinicId)
        {
            // Ensure every brand has a BrandAmount row for this doctor+clinic
            var allBrands = await _db.Brands.ToListAsync();
            var existingBas = await _db.BrandAmounts
                .Where(ba => ba.DoctorId == doctorId && ba.ClinicId == clinicId)
                .ToListAsync();
            var existingBrandIds = new HashSet<long>(existingBas.Select(ba => ba.BrandId));

            var toAdd = allBrands
                .Where(b => !existingBrandIds.Contains(b.Id))
                .Select(b => VaccineAPI.Services.BrandAmountProvisioner.Ensure(_db, b.Id, doctorId, clinicId))
                .ToList();

            if (toAdd.Count > 0)
            {
                await _db.SaveChangesAsync();
                existingBas.AddRange(toAdd);
            }

            var vaccineBrands = await _db.VaccineBrands
                .Include(vb => vb.Vaccine)
                .ToListAsync();

            var result = existingBas
                .Join(allBrands,
                    ba => ba.BrandId,
                    b => b.Id,
                    (ba, b) => new BrandAmountDTO
                    {
                        Id = ba.Id,
                        BrandId = ba.BrandId,
                        BrandName = b.Name,
                        VaccineName = "",
                        SalePrice = ba.SalePrice
                    })
                .OrderBy(d => d.BrandName)
                .ToList();

            return new Response<List<BrandAmountDTO>>(true, null, result);
        }

        [HttpPut]
        public async Task<Response<string>> UpdateAmounts([FromBody] List<BrandAmountDTO> dtos)
        {
            if (dtos.Any(d => d.PaId.HasValue) || AuthContext.Current?.Role == "PA")
            {
                return new Response<string>(false, "You do not have permission to update brand prices.", null);
            }

            // The body names rows by id only, so the class-level [Owns] filters see no clinic or doctor to check.
            // Check every row's clinic here: one row of another practice refuses the whole save (nothing written).
            // No token while the API is in Log mode passes, as in every other ownership check (CallerGuard.OwnsClinic).
            var ids = dtos.Select(d => d.Id).Distinct().ToList();
            var rows = await _db.BrandAmounts.Where(ba => ids.Contains(ba.Id)).ToListAsync();
            foreach (var clinicId in rows.Select(r => r.ClinicId).Distinct())
            {
                if (!CallerGuard.OwnsClinic(_db, clinicId))
                    return new Response<string>(false, "This record belongs to another practice or account.", null);
            }

            foreach (var dto in dtos)
            {
                var ba = rows.FirstOrDefault(r => r.Id == dto.Id);
                if (ba != null)
                {
                    ba.SalePrice = dto.SalePrice;
                }
            }
            await _db.SaveChangesAsync();
            return new Response<string>(true, null, "Prices updated");
        }
    }
}
