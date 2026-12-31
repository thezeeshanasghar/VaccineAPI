using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;


var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

builder.Services.AddControllers(options => options.SuppressImplicitRequiredAttributeForNonNullableReferenceTypes = true).AddNewtonsoftJson(options => { options.UseMemberCasing(); });
builder.Services.AddCors(p => p.AddPolicy("corsapp", builder => { builder.WithOrigins("*").AllowAnyMethod().AllowAnyHeader().WithExposedHeaders("Content-Disposition", "X-Auth-Token"); }));
builder.Services.AddHttpContextAccessor();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddAutoMapper(AppDomain.CurrentDomain.GetAssemblies());
builder.Services.AddScoped<VaccineAPI.Services.InventoryTransactionService>();
builder.Services.AddHostedService<VaccineAPI.Services.PushReminderService>();
builder.Services.AddHostedService<VaccineAPI.Services.PaymentProofCleanupService>();

// Inventory safety switches (appsettings "Inventory": {...}).
//  StrictInvariants        : true = a batch whose quantity disagrees with its ledger rows aborts the
//                            request, doses included; false (default) = it is only logged. Keep it false on live:
//                            a dose given or ungiven must never be refused over stock. RefuseNewDrift covers the rest.
//  RefuseNewDrift          : true (default) = a request that would itself make a batch disagree with its ledger is
//                            refused. Damage that was already there never blocks anything.
//  EnforceSingleWriter     : true = any inventory write that did not come from the inventory service is
//                            refused at SaveChanges; false (default) = it is only logged.
//  ExcludeExpiredFromFefo  : true (default) = an expired batch is never picked for a give; the expiry date
//                            itself is still usable (the last valid day).
VaccineAPI.Services.InventoryTransactionService.StrictInvariants = builder.Configuration.GetValue<bool>("Inventory:StrictInvariants");
VaccineAPI.Services.InventoryTransactionService.RefuseNewDrift = builder.Configuration.GetValue<bool?>("Inventory:RefuseNewDrift") ?? true;
// An expiry date is the LAST day a batch may be used; an expired batch is never given. On unless config says otherwise.
VaccineAPI.Services.InventoryTransactionService.ExcludeExpiredFromFefo = builder.Configuration.GetValue<bool?>("Inventory:ExcludeExpiredFromFefo") ?? true;
VaccineAPI.Models.Context.EnforceSingleInventoryWriter = builder.Configuration.GetValue<bool>("Inventory:EnforceSingleWriter");
VaccineAPI.Services.InventoryTransactionService.OnInvariantViolation = msg => Console.Error.WriteLine("[INVENTORY-INVARIANT] " + msg);

// Session-token settings (appsettings "Auth": { "Mode": "Log|Enforce|Off", "TokenSecret": "<32+ chars>" }).
VaccineAPI.AuthContext.Configure(builder.Configuration);

// Swagger, stack-trace pages and full SQL logging are off unless "Diagnostics:Verbose" (or the
// DiagnosticsVerbose env var) is true. Production runs with ASPNETCORE_ENVIRONMENT=Development,
// so this flag is used instead of the environment name.
bool verboseDiagnostics = builder.Configuration.GetValue<bool?>("Diagnostics:Verbose")
    ?? string.Equals(Environment.GetEnvironmentVariable("DiagnosticsVerbose"), "true", StringComparison.OrdinalIgnoreCase);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection") ?? Environment.GetEnvironmentVariable("DefaultConnection");
var serverVersion = new MySqlServerVersion(new Version(8, 0, 31));

builder.Services.AddDbContext<VaccineAPI.Models.Context>(
    dbContextOptions => dbContextOptions
        .UseMySql(connectionString, serverVersion)
        // Full SQL with parameter values (patient data, passwords) only while developing.
        .LogTo(Console.WriteLine, verboseDiagnostics ? LogLevel.Information : LogLevel.Warning)
        .EnableSensitiveDataLogging(verboseDiagnostics)
        .EnableDetailedErrors(verboseDiagnostics)
);

var app = builder.Build();

VaccineAPI.AuthContext.Accessor = app.Services.GetRequiredService<IHttpContextAccessor>();
VaccineAPI.Services.PushService.Configure(app.Configuration, app.Services.GetRequiredService<IServiceScopeFactory>());

if (verboseDiagnostics)
{
    app.UseDeveloperExceptionPage();
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();
app.UseCors("corsapp");
app.UseAuthorization();
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(
           Path.Combine(builder.Environment.ContentRootPath, "Resources")),
    RequestPath = "/Resources"
});

// After static files so /Resources stays as it was; before controllers so every API call is checked.
app.UseMiddleware<VaccineAPI.AuthMiddleware>();

app.MapControllers();

// Deploy check: not under /api/, so the auth middleware treats it as public. Says nothing about auth mode
// (that would tell an anonymous caller whether requests are enforced); the mode is logged at startup instead.
app.MapGet("/health", async (VaccineAPI.Models.Context db) =>
{
    bool dbOk;
    try { dbOk = await db.Database.CanConnectAsync(); } catch { dbOk = false; }
    var body = new { status = dbOk ? "ok" : "degraded", db = dbOk, utc = DateTime.UtcNow };
    return dbOk ? Results.Ok(body) : Results.Json(body, statusCode: 503);
});
Console.WriteLine($"[AUTH] startup mode={VaccineAPI.AuthContext.Mode} enforcing={VaccineAPI.AuthContext.Enforcing}");

app.Run();
