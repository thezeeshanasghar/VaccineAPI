using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace VaccineAPI.Models
{
    public class Context : DbContext
    {
        public Context(DbContextOptions<Context> options) : base(options)
        {

        }

        // Stock and BrandAmount carry an app-incremented optimistic concurrency token
        // ([ConcurrencyCheck] RowVersion — MySQL has no native rowversion type). EF only
        // uses the token's CURRENT value in the UPDATE's WHERE clause; it never bumps it.
        // Bumping here, centrally, means every existing and future write site gets
        // concurrency protection for free with no per-controller code.
        private void BumpConcurrencyTokens()
        {
            foreach (var entry in ChangeTracker.Entries<Stock>())
                if (entry.State == EntityState.Modified)
                    entry.Entity.RowVersion++;

            foreach (var entry in ChangeTracker.Entries<BrandAmount>())
                if (entry.State == EntityState.Modified)
                    entry.Entity.RowVersion++;

            foreach (var entry in ChangeTracker.Entries<UnbatchedUse>())
                if (entry.State == EntityState.Modified)
                    entry.Entity.RowVersion++;
        }

        // ---- single-writer enforcement -------------------------------------------------------
        // Inventory state (batch quantity / purchased quantity / closed flag / clinic, the BrandAmount
        // counter, and every ledger row) may only be written by InventoryTransactionService, which
        // marks each entity it writes. Any other write that reaches SaveChanges is reported (and, when
        // EnforceSingleInventoryWriter is true, refused). This is a runtime check, unlike a source scan.
        public static bool EnforceSingleInventoryWriter { get; set; } = false;
        private readonly System.Collections.Generic.HashSet<object> _inventoryWriteMarks =
            new System.Collections.Generic.HashSet<object>(ReferenceEqualityComparer.Instance);
        public void MarkInventoryWrite(object entity) => _inventoryWriteMarks.Add(entity);
        // Test fixtures only: a context that seeds baseline rows directly (never used by API code).
        public bool BypassInventoryWriterCheck { get; set; }

        private void CheckInventoryWriters()
        {
            if (BypassInventoryWriterCheck) return;
            RefuseInventoryDeletes();
            var violations = new System.Collections.Generic.List<string>();
            foreach (var e in ChangeTracker.Entries())
            {
                if (e.State != EntityState.Added && e.State != EntityState.Modified) continue;
                if (_inventoryWriteMarks.Contains(e.Entity)) continue;
                switch (e.Entity)
                {
                    case Stock st when e.State == EntityState.Added || Touched(e, nameof(Stock.Quantity), nameof(Stock.OriginalQuantity), nameof(Stock.IsClosed), nameof(Stock.ClinicId), nameof(Stock.BrandId)):
                        violations.Add($"Stock {st.Id} written outside the inventory service"); break;
                    case BrandAmount ba when e.State == EntityState.Added || Touched(e, nameof(BrandAmount.Quantity)):
                        violations.Add($"BrandAmount {ba.Id} counter written outside the inventory service"); break;
                    case InventoryTransaction tx:
                        violations.Add($"Ledger row {tx.Id} written outside the inventory service"); break;
                }
            }
            if (violations.Count == 0) return;
            var msg = "UNAUTHORISED INVENTORY WRITE: " + string.Join("; ", violations);
            VaccineAPI.Services.InventoryTransactionService.OnInvariantViolation?.Invoke(msg);
            if (EnforceSingleInventoryWriter)
                throw new VaccineAPI.Services.InventoryInvariantException(msg);
        }

        // Batches and ledger rows are never deleted by any code path, whatever the switch above says. Deleting them
        // (a bill edit and a transfer undo once did, before 27 Aug 2026) leaves movements that point at nothing.
        private void RefuseInventoryDeletes()
        {
            var gone = ChangeTracker.Entries().Where(e => e.State == EntityState.Deleted)
                .Select(e => e.Entity is Stock st ? $"batch {st.Id}" : e.Entity is InventoryTransaction tx ? $"ledger row {tx.Id}" : null)
                .Where(x => x != null).ToList();
            if (gone.Count == 0) return;
            var msg = "INVENTORY DELETE REFUSED: " + string.Join(", ", gone) + ". Reverse the movement instead.";
            VaccineAPI.Services.InventoryTransactionService.OnInvariantViolation?.Invoke(msg);
            throw new VaccineAPI.Services.InventoryInvariantException(msg);
        }

        private static bool Touched(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry e, params string[] props)
        {
            foreach (var p in props)
                if (e.Property(p).IsModified) return true;
            return false;
        }

        // Every Notification row inserted anywhere also becomes a push to that recipient's devices.
        // Collected before the save (entities become Unchanged afterwards) and sent after it succeeds.
        private System.Collections.Generic.List<Notification> PendingNotificationPushes() =>
            ChangeTracker.Entries<Notification>().Where(e => e.State == EntityState.Added).Select(e => e.Entity).ToList();

        private static void DispatchPushes(System.Collections.Generic.List<Notification> list)
        {
            foreach (var n in list)
            {
                var data = new System.Collections.Generic.Dictionary<string, string>
                {
                    ["type"] = n.Type ?? "",
                    ["notificationId"] = n.Id.ToString()
                };
                if (n.ChildId.HasValue) data["childId"] = n.ChildId.Value.ToString();
                if (n.BookingId.HasValue) data["bookingId"] = n.BookingId.Value.ToString();
                VaccineAPI.Services.PushService.Send(n.RecipientType, n.RecipientId, n.Title, n.Message, data);
            }
        }

        // Patients registered through this Context, so building their schedule is not logged dose by dose.
        private readonly System.Collections.Generic.HashSet<long> _registeredPatients = new();

        public override int SaveChanges(bool acceptAllChangesOnSuccess)
        {
            BumpConcurrencyTokens();
            CheckInventoryWriters();
            var pushes = PendingNotificationPushes();
            var log = VaccineAPI.Services.PatientDoseLog.Collect(this, _registeredPatients);
            var n = base.SaveChanges(acceptAllChangesOnSuccess);
            VaccineAPI.Services.PatientDoseLog.Write(this, log, _registeredPatients);
            _inventoryWriteMarks.Clear();
            DispatchPushes(pushes);
            return n;
        }

        public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            BumpConcurrencyTokens();
            CheckInventoryWriters();
            var pushes = PendingNotificationPushes();
            var log = VaccineAPI.Services.PatientDoseLog.Collect(this, _registeredPatients);
            var n = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
            await VaccineAPI.Services.PatientDoseLog.WriteAsync(this, log, _registeredPatients, cancellationToken);
            _inventoryWriteMarks.Clear();
            DispatchPushes(pushes);
            return n;
        }

        public DbSet<Vaccine> Vaccines { get; set; }
        public DbSet<VaccineInfo> VaccineInfos { get; set; }
        public DbSet<User> Users { get; set; }
        public DbSet<Schedule> Schedules { get; set; }
        public DbSet<Message> Messages { get; set; }
        public DbSet<Booking> Bookings { get; set; }
        public DbSet<Notification> Notifications { get; set; }
        public DbSet<HomeServiceCity> HomeServiceCities { get; set; }
        public DbSet<FollowUp> FollowUps { get; set; }
        public DbSet<Dose> Doses { get; set; }
        public DbSet<DoctorSchedule> DoctorSchedules { get; set; }
        public DbSet<Doctor> Doctors { get; set; }
        public DbSet<Clinic> Clinics { get; set; }
        public DbSet<Child> Childs { get; set; }
        // public DbSet<BrandInventory> BrandInventorys { get; set; }
        public DbSet<BrandAmount> BrandAmounts { get; set; }
        public DbSet<Brand> Brands { get; set; }
        public DbSet<NormalRange> NormalRanges { get; set; }
        public DbSet<City> Cities { get; set; }
        public DbSet<Agent> Agents { get; set; }
        public DbSet<AgentVaccineFeeOverride> AgentVaccineFeeOverrides { get; set; }
        public DbSet<AgentReferral> AgentReferrals { get; set; }
        public DbSet<Invoice> Invoices { get; set; }
        public DbSet<Bill> Bills { get; set; }
        public DbSet<Stock> Stocks { get; set; }
        public DbSet<AdjustStock> AdjustStocks { get; set; }
        public DbSet<PersonalAssistant> PersonalAssistant { get; set; }
        public DbSet<PaAccess> PaAccess { get; set; }
        public DbSet<PaPermission> PaPermissions { get; set; }
        public DbSet<DoctorTravelQuick> DoctorTravelQuick { get; set; }
        public DbSet<DoctorCustomQuick> DoctorCustomQuick { get; set; }
        public DbSet<PaActivityLog> PaActivityLogs { get; set; }
        public DbSet<Manager> Manager { get; set; }
        public DbSet<ManagerAccess> ManagerAccess { get; set; }
        public DbSet<ManagerPermission> ManagerPermissions { get; set; }
        public DbSet<InvoiceSubmission> InvoiceSubmissions { get; set; }
        public DbSet<Fee> Fee { get; set; }
        public DbSet<VaccineBrand> VaccineBrands { get; set; }
        public DbSet<StockTransfer> StockTransfers { get; set; }
        public DbSet<DirectSale> DirectSales { get; set; }
        public DbSet<Supplier> Suppliers { get; set; }
        public DbSet<SupplierPayment> SupplierPayments { get; set; }
        public DbSet<PaCashHandover> PaCashHandovers { get; set; }
        public DbSet<PaShift> PaShifts { get; set; }
        public DbSet<DeviceToken> DeviceTokens { get; set; }
        public DbSet<AppLoginSent> AppLoginSent { get; set; }
        public DbSet<DoctorDeletionRequest> DoctorDeletionRequests { get; set; }
        public DbSet<PushLog> PushLogs { get; set; }
        public DbSet<PushAttempt> PushAttempts { get; set; }
        public DbSet<PaLocation> PaLocations { get; set; }
        public DbSet<Expense> Expenses { get; set; }
        public DbSet<PAAssignment> PAAssignments { get; set; }
        public DbSet<PaPayableAdjustment> PaPayableAdjustments { get; set; }
        public DbSet<InvoiceAmendment> InvoiceAmendments { get; set; }
        public DbSet<InventoryTransaction> InventoryTransactions { get; set; }
        public DbSet<UnbatchedUse> UnbatchedUses { get; set; }
        public DbSet<IdempotencyKey> IdempotencyKeys { get; set; }
        public DbSet<FeatureFlag> FeatureFlags { get; set; }
        public DbSet<ScheduleMinAgeFloorLog> ScheduleMinAgeFloorLogs { get; set; }
        public DbSet<FinancialAuditRow> FinancialAudit { get; set; }
        public DbSet<PAAssignmentSchedule> PAAssignmentSchedules { get; set; }
        public DbSet<VaccineRefusal> VaccineRefusals { get; set; }
        public DbSet<Refrigerator> Refrigerators { get; set; }
        public DbSet<TemperatureReading> TemperatureReadings { get; set; }
        public DbSet<ColdChainApprovalLog> ColdChainApprovalLogs { get; set; }
        public DbSet<AppEmailSetting> AppEmailSettings { get; set; }
        public DbSet<SalesReportLog> SalesReportLogs { get; set; }
        public DbSet<PaymentProof> PaymentProofs { get; set; }
        public DbSet<PaymentProofImage> PaymentProofImages { get; set; }
        public DbSet<PaymentProofLink> PaymentProofLinks { get; set; }
        public DbSet<OnlineMatch> OnlineMatches { get; set; }
        public DbSet<PaymentProofStart> PaymentProofStarts { get; set; }
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            foreach (var entity in modelBuilder.Model.GetEntityTypes())
            {
                var tableName = entity.GetTableName();
                if (!string.IsNullOrEmpty(tableName))
                {
                    entity.SetTableName(tableName.ToLower());
                }
            }
            modelBuilder.Entity<HomeServiceCity>().ToTable("home_service_cities");
            // Instants are stored UTC and must leave the API with an explicit Z. Convention: DateTime properties
            // named *At plus the four legacy instant names below. Date-only columns are never touched.
            var instantNames = new System.Collections.Generic.HashSet<string> { "ActionDate", "ApprovalDate", "PaidDate", "ValidUpto" };
            var toUtc = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>(
                v => v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : v,
                v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
            var toUtcNullable = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime?, DateTime?>(
                v => v.HasValue && v.Value.Kind == DateTimeKind.Local ? v.Value.ToUniversalTime() : v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
            foreach (var et in modelBuilder.Model.GetEntityTypes())
            {
                foreach (var prop in et.GetProperties())
                {
                    if (!(prop.Name.EndsWith("At") || instantNames.Contains(prop.Name))) continue;
                    if (prop.ClrType == typeof(DateTime)) prop.SetValueConverter(toUtc);
                    else if (prop.ClrType == typeof(DateTime?)) prop.SetValueConverter(toUtcNullable);
                }
            }

            // Schedule due/given dates are PKT calendar days and are never stored with a time
            // (TIMESTAMP_SPEC section 11). Every write path is reduced to the day here, so no endpoint
            // or client can bring back a "...19:00:00" row. Reads are unchanged.
            modelBuilder.Entity<Schedule>().Property(s => s.Date).HasConversion(
                new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>(
                    v => Pkt.DayOf(v),
                    v => v));
            modelBuilder.Entity<Schedule>().Property(s => s.GivenDate).HasConversion(
                new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime?, DateTime?>(
                    v => Pkt.DayOf(v),
                    v => v));

            // One movement can be reversed at most once (NULLs are allowed to repeat).
            modelBuilder.Entity<InventoryTransaction>().HasIndex(t => t.ReversesTransactionId).IsUnique();
            // A ClientRequestId can be accepted at most once per doctor and endpoint.
            modelBuilder.Entity<IdempotencyKey>().HasIndex(k => new { k.DoctorId, k.Endpoint, k.ClientRequestId }).IsUnique();
            // One BrandAmount row per (brand, doctor, clinic).
            modelBuilder.Entity<BrandAmount>().HasIndex(b => new { b.BrandId, b.DoctorId, b.ClinicId }).IsUnique();
            // One live (pending or claimed) unbatched use per schedule.
            modelBuilder.Entity<UnbatchedUse>().HasIndex(u => u.ActiveScheduleKey).IsUnique();
            modelBuilder.Entity<User>().HasData(new User() { Id = 1, MobileNumber = "3331231231", Password = "1234", UserType = "SUPERADMIN", CountryCode = "92" });
        }
    }
}
