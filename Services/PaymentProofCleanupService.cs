using Microsoft.EntityFrameworkCore;
using VaccineAPI.Models;

namespace VaccineAPI.Services
{
    // Deletes payment screenshots 7 days after upload (spec D3). Hourly, UTC, catches up on start, idempotent:
    // the bytes row goes, the proof row stays with DeletedAt and its fingerprint (rule 5).
    public class PaymentProofCleanupService : BackgroundService
    {
        private readonly IServiceScopeFactory _scopes;
        public PaymentProofCleanupService(IServiceScopeFactory scopes) { _scopes = scopes; }

        protected override async Task ExecuteAsync(CancellationToken ct)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(60), ct); } catch (TaskCanceledException) { return; }
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var scope = _scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<Context>();
                    int n = RunOnce(db, DateTime.UtcNow);
                    if (n > 0) Console.WriteLine("[PROOF] deleted " + n + " screenshot(s) older than 7 days");
                }
                catch (Exception e) { Console.Error.WriteLine("[PROOF] cleanup failed: " + e.Message); }
                try { await Task.Delay(TimeSpan.FromHours(1), ct); } catch (TaskCanceledException) { }
            }
        }

        public static int RunOnce(Context db, DateTime nowUtc)
        {
            int total = 0;
            while (true)
            {
                var due = db.PaymentProofs.Where(p => p.DeletedAt == null && p.DeleteAfter <= nowUtc)
                            .OrderBy(p => p.DeleteAfter).Take(200).ToList();
                if (due.Count == 0) return total;
                var ids = due.Select(p => p.Id).ToList();
                db.PaymentProofImages.RemoveRange(db.PaymentProofImages.Where(i => ids.Contains(i.ProofId)));
                foreach (var p in due) p.DeletedAt = nowUtc;
                db.SaveChanges();
                total += due.Count;
            }
        }
    }
}
