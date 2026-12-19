using VaccineAPI;
using Xunit;

namespace VaccineAPI.Tests.Cases
{
    public class FeatureGateTests
    {
        [Theory]
        [InlineData("GET", "/api/Dashboard/advanced", "AllowAnalytics")]
        [InlineData("GET", "/api/Expense", "AllowFinancial")]
        [InlineData("DELETE", "/api/Expense/5", "AllowFinancial")]
        [InlineData("GET", "/api/pnl", "AllowFinancial")]
        [InlineData("POST", "/api/ColdChain/readings", "AllowColdChain")]
        [InlineData("GET", "/api/coldchain/approvals/rollup", "AllowColdChain")]
        [InlineData("POST", "/api/Agent", "AllowAgent")]
        [InlineData("PUT", "/api/Agent/7", "AllowAgent")]
        [InlineData("GET", "/api/Agent/summary", "AllowAgent")]
        [InlineData("GET", "/api/Agent/7/report", "AllowAgent")]
        [InlineData("PUT", "/api/Agent/7/fee-overrides/3", "AllowAgent")]
        [InlineData("GET", "/api/Referral/doctor/1", "AllowAgent")]
        [InlineData("PUT", "/api/Referral/9/reject", "AllowAgent")]
        [InlineData("POST", "/api/PersonalAssistant/signup", "AllowAssistant")]
        [InlineData("POST", "/api/Manager/signup/", "AllowManager")]
        public void Doctor_needs_the_flag_for_gated_endpoints(string method, string path, string flag)
            => Assert.Equal(flag, FeatureGate.RequiredFlag("DOCTOR", method, path));

        // Shared with always-on features (patient registration, visit assignment, stock).
        [Theory]
        [InlineData("GET", "/api/Agent")]
        [InlineData("GET", "/api/Agent/Names")]
        [InlineData("GET", "/api/Agent/7")]
        [InlineData("GET", "/api/Referral/match")]
        [InlineData("PUT", "/api/Referral/9/convert")]
        [InlineData("GET", "/api/Referral/9")]
        [InlineData("GET", "/api/PersonalAssistant/doctor/1")]
        [InlineData("GET", "/api/Manager/doctor/1")]
        [InlineData("GET", "/api/Dashboard/1")]
        [InlineData("GET", "/api/Stock/sales-report")]
        public void Shared_endpoints_stay_open(string method, string path)
            => Assert.Null(FeatureGate.RequiredFlag("DOCTOR", method, path));

        [Theory]
        [InlineData("SUPERADMIN")]
        [InlineData("AGENT")]
        [InlineData("PARENT")]
        public void Admin_agent_and_parent_are_never_gated(string role)
        {
            Assert.Null(FeatureGate.RequiredFlag(role, "GET", "/api/Agent/7/report"));
            Assert.Null(FeatureGate.RequiredFlag(role, "GET", "/api/Expense"));
        }

        [Fact]
        public void Pa_and_manager_follow_their_doctors_flag()
        {
            Assert.Equal("AllowColdChain", FeatureGate.RequiredFlag("PA", "POST", "/api/ColdChain/readings"));
            Assert.Equal("AllowAnalytics", FeatureGate.RequiredFlag("MANAGER", "GET", "/api/Dashboard/advanced"));
        }

        [Fact]
        public void Only_the_doctor_is_stopped_from_adding_pas_and_managers()
        {
            Assert.Null(FeatureGate.RequiredFlag("PA", "POST", "/api/PersonalAssistant/signup"));
            Assert.Null(FeatureGate.RequiredFlag("MANAGER", "POST", "/api/Manager/signup"));
        }
    }
}
