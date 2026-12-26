using System.Linq;
using VaccineAPI.Models;

namespace VaccineAPI
{
    // For routes that return a parent's password or sign-in link. A staff token is required in EVERY Auth mode:
    // CallerGuard and [Owns] let a caller with no token through while Auth:Mode is Log.
    public static class StaffGuard
    {
        // Null when the caller may message this patient's parent, else the reason to show.
        public static string? Refusal(Context db, Child? child)
        {
            var id = AuthContext.Current;
            if (id == null) return "Please sign out and sign in again.";
            bool staff = id.Role == "DOCTOR" || id.Role == "PA" || id.Role == "MANAGER" || id.Role == "SUPERADMIN";
            if (!staff || child == null || !CallerGuard.OwnsChild(db, child.Id)) return "Not authorized for this patient.";
            if (id.Role == "PA" && !db.PaAccess.Any(a => a.PersonalAssistantId == id.PaId && a.ClinicId == child.ClinicId))
                return "Not authorized for this clinic.";
            return null;
        }
    }
}
