using System;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using VaccineAPI.Models;

namespace VaccineAPI
{
    // Doctor AllowXxx flags (ticked in VacAdmin) enforced on the API, not only by hiding menu items.
    // Only endpoints that belong to the gated page are listed: endpoints shared with always-on
    // features (agent list and referral match/convert on patient registration, PA lists used to
    // assign visits, stock reports) stay open. Applies to staff of a doctor (DOCTOR, PA, MANAGER)
    // whose request carries a token; SUPERADMIN, AGENT and PARENT are never gated here.
    // Spec: ROUTE_GUARDS_SPEC.md (workspace root), Phase 2.
    public static class FeatureGate
    {
        private sealed class Rule
        {
            public string Methods = "*";              // "*" or e.g. "GET" / "PUT,DELETE"
            public Regex Path = null!;
            public string Flag = "";
            public bool DoctorOnly;                   // gate only the doctor's own account
        }

        private static Rule R(string methods, string pattern, string flag, bool doctorOnly = false) => new Rule
        {
            Methods = methods,
            Path = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled),
            Flag = flag,
            DoctorOnly = doctorOnly,
        };

        private static readonly Rule[] Rules =
        {
            R("GET", @"^/api/dashboard/advanced$", "AllowAnalytics"),

            R("*", @"^/api/expense(/|$)", "AllowFinancial"),
            R("*", @"^/api/pnl(/|$)", "AllowFinancial"),

            R("*", @"^/api/coldchain(/|$)", "AllowColdChain"),

            R("POST", @"^/api/agent$", "AllowAgent"),
            R("PUT,DELETE", @"^/api/agent/\d+$", "AllowAgent"),
            R("GET", @"^/api/agent/summary$", "AllowAgent"),
            R("GET", @"^/api/agent/\d+/report$", "AllowAgent"),
            R("*", @"^/api/agent/\d+/fee-overrides(/|$)", "AllowAgent"),
            R("GET", @"^/api/referral/doctor/\d+$", "AllowAgent"),
            R("PUT", @"^/api/referral/\d+/(reject|clinic)$", "AllowAgent"),

            // Adding new accounts only: existing PAs and managers keep working when the flag is off.
            R("POST", @"^/api/personalassistant/signup$", "AllowAssistant", doctorOnly: true),
            R("POST", @"^/api/manager/signup$", "AllowManager", doctorOnly: true),
        };

        // The flag this request needs, or null when the request is not gated.
        public static string? RequiredFlag(string role, string method, string rawPath)
        {
            if (role != "DOCTOR" && role != "PA" && role != "MANAGER") return null;
            string p = (rawPath ?? "").TrimEnd('/');
            string m = (method ?? "").ToUpperInvariant();
            foreach (var r in Rules)
            {
                if (r.DoctorOnly && role != "DOCTOR") continue;
                if (r.Methods != "*" && !r.Methods.Split(',').Contains(m)) continue;
                if (r.Path.IsMatch(p)) return r.Flag;
            }
            return null;
        }

        public static bool DoctorHasFlag(Context db, long doctorId, string flag)
        {
            var q = db.Doctors.AsNoTracking().Where(d => d.Id == doctorId);
            switch (flag)
            {
                case "AllowAnalytics": return q.Select(d => d.AllowAnalytics).FirstOrDefault();
                case "AllowFinancial": return q.Select(d => d.AllowFinancial).FirstOrDefault();
                case "AllowColdChain": return q.Select(d => d.AllowColdChain).FirstOrDefault();
                case "AllowAgent": return q.Select(d => d.AllowAgent).FirstOrDefault();
                case "AllowAssistant": return q.Select(d => d.AllowAssistant).FirstOrDefault();
                case "AllowManager": return q.Select(d => d.AllowManager).FirstOrDefault();
                default: return false;
            }
        }
    }
}
