using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VaccineAPI.Models;

namespace VaccineAPI.Tests.Infrastructure;

/// <summary>
/// One SQLite in-memory database per test, using the production Context (same model, same
/// SaveChanges RowVersion bump). SQLite is not MySQL, so this proves logic and invariants,
/// not MySQL-specific behaviour (locking modes, collations).
/// </summary>
public sealed class TestDb : IDisposable
{
    static TestDb() { VaccineAPI.Services.InventoryTransactionService.StrictInvariants = true; VaccineAPI.Models.Context.EnforceSingleInventoryWriter = true; }

    private readonly SqliteConnection _conn;
    public DbContextOptions<Context> Options { get; }

    private readonly bool _noCaseLots;

    /// <param name="noCaseLots">true = Stock.BatchLot compares ignoring case, as MySQL's default collation does.</param>
    public TestDb(bool noCaseLots = false)
    {
        _noCaseLots = noCaseLots;
        _conn = new SqliteConnection("DataSource=:memory:");
        _conn.Open();
        Options = new DbContextOptionsBuilder<Context>().UseSqlite(_conn).Options;
        using var db = NewContext();
        db.Database.EnsureCreated();
    }

    /// <summary>A fresh Context (fresh change tracker) on the same database.</summary>
    public Context NewContext() => _noCaseLots ? new NoCaseLotContext(Options) : new Context(Options);

    public void Dispose() => _conn.Dispose();
}

/// <summary>The production Context with MySQL's case-insensitive comparison on the lot text.</summary>
public sealed class NoCaseLotContext : Context
{
    public NoCaseLotContext(DbContextOptions<Context> options) : base(options) { }
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<Stock>().Property(s => s.BatchLot).UseCollation("NOCASE");
    }
}
