using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using VaccineAPI.Controllers;
using VaccineAPI.Models;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases;

/// <summary>The invoice PDF: its number, its file name, who counts as "the parent downloaded it", and that issuing one
/// invoice never loads the others (that made Save & Download take seconds on the live table).</summary>
[Collection("AuthStatics")]
public class InvoicePdfTests : IDisposable
{
    private readonly IHttpContextAccessor? _saved = AuthContext.Accessor;
    private readonly StockWorld w = new();
    private readonly Host _host = new();
    private static readonly string Yr = DateTime.UtcNow.ToString("yy");

    public InvoicePdfTests()
    {
        using var db = w.NewContext();
        db.BypassInventoryWriterCheck = true;
        var c = db.Childs.First(x => x.Id == w.ChildId); c.Name = "Ali  Raza Khan"; c.FatherName = "F"; c.City = "C"; c.CNIC = "1";
        var d = db.Doctors.First(); d.DisplayName = "Dr T"; d.AdditionalInfo = "MBBS";
        var cl = db.Clinics.First(x => x.Id == w.ClinicA); cl.MonogramImage = "none.png"; cl.Address = "A"; cl.PhoneNumber = "1";
        foreach (var s in db.Schedules.Where(s => s.ChildId == w.ChildId)) { s.IsDone = true; s.GivenDate = StockWorld.Today; s.BrandId = w.BrandId; }
        db.SaveChanges();
    }

    public void Dispose() { AuthContext.Accessor = _saved; w.Dispose(); Directory.Delete(_host.ContentRootPath, true); }

    private sealed class Host : Microsoft.AspNetCore.Hosting.IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "VaccineAPI.Tests";
        public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
        public string WebRootPath { get; set; } = Path.GetTempPath();
        public string EnvironmentName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = Directory.CreateTempSubdirectory("invoicepdf").FullName;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private static void As(string? role)
    {
        var http = new DefaultHttpContext();
        if (role != null) http.Items["auth.identity"] = new AuthIdentity { UserId = 1, Role = role };
        AuthContext.Accessor = new HttpContextAccessor { HttpContext = http };
    }

    private T Call<T>(Func<ChildController, IActionResult> f, Action<Context>? after = null) where T : IActionResult
    {
        using var db = w.NewContext();
        var r = f(new ChildController(db, null!, _host, new ConfigurationBuilder().Build()) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } });
        after?.Invoke(db);
        return Assert.IsType<T>(r);
    }

    private FileContentResult Issue(Action<Context>? after = null) =>
        Call<FileContentResult>(c => c.DownloadInvoicePDFUpdated((int)w.ChildId, StockWorld.Today, StockWorld.Today, 0), after);
    private FileContentResult Redownload() => Call<FileContentResult>(c => c.GetInvoiceFileByDate(w.ChildId, StockWorld.Today));

    private void Others(params string[] numbers)
    {
        using var db = w.NewContext();
        foreach (var n in numbers) db.Invoices.Add(new Invoice { InvoiceId = n, ChildId = 999, DoctorId = w.DoctorId, ClinicId = w.ClinicA, DoseId = w.Dose1Id });
        db.SaveChanges();
    }

    [Fact]
    public void Both_buttons_give_the_same_name_with_the_invoice_number()
    {
        As("DOCTOR"); Others(Yr + "004856");
        Assert.Equal($"Ali_Raza_Khan_Invoice_{Yr}004857.pdf", Issue().FileDownloadName);
        Assert.Equal($"Ali_Raza_Khan_Invoice_{Yr}004857.pdf", Redownload().FileDownloadName);
        // An edited visit gets a new number, and the name follows it.
        Assert.Equal($"Ali_Raza_Khan_Invoice_{Yr}004858.pdf", Issue().FileDownloadName);
        Assert.Equal($"Ali_Raza_Khan_Invoice_{Yr}004858.pdf", Redownload().FileDownloadName);
    }

    [Fact]
    public void Next_number_ignores_other_years_and_odd_values()
    {
        As("DOCTOR"); Others("01999999", Yr + "000012", Yr + "000009", Yr + "ABC", "", Yr);
        Assert.EndsWith($"_{Yr}000013.pdf", Issue().FileDownloadName);
    }

    [Fact]
    public void First_invoice_of_a_year_is_number_one()
    {
        As("DOCTOR"); Others("01000500");
        Assert.EndsWith($"_{Yr}000001.pdf", Issue().FileDownloadName);
    }

    [Fact]
    public void Issuing_one_invoice_does_not_load_the_others()
    {
        As("DOCTOR"); Others(Enumerable.Range(1, 50).Select(i => Yr + i.ToString("D6")).ToArray());
        int tracked = -1;
        Issue(db => tracked = db.ChangeTracker.Entries<Invoice>().Count());
        Assert.Equal(2, tracked);   // the visit's own two doses
    }

    [Fact]
    public void People_issuing_at_the_same_moment_get_different_numbers_and_their_own_pdf()
    {
        As("DOCTOR"); Others(Yr + "000100");
        var kids = Enumerable.Range(1, 8).Select(i =>
        {
            var (child, schedule) = w.AddChild();
            using var db = w.NewContext();
            db.BypassInventoryWriterCheck = true;
            var c = db.Childs.First(x => x.Id == child); c.Name = "Kid " + i; c.FatherName = "F"; c.City = "C"; c.CNIC = "1";
            var s = db.Schedules.First(x => x.Id == schedule); s.IsDone = true; s.GivenDate = StockWorld.Today; s.BrandId = w.BrandId;
            db.SaveChanges();
            return (int)child;
        }).ToList();
        using var file = new FileDb(w);   // the shared in-memory database has one connection, so it cannot run side by side

        using var start = new Barrier(kids.Count);
        var names = new System.Collections.Concurrent.ConcurrentDictionary<int, (string Name, byte[] Pdf)>();
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var threads = kids.Select(kid => new Thread(() =>
        {
            As("DOCTOR");
            using var db = file.NewContext();
            var c = new ChildController(db, null!, _host, new ConfigurationBuilder().Build()) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
            start.SignalAndWait();
            try
            {
                var r = (FileContentResult)c.DownloadInvoicePDFUpdated(kid, StockWorld.Today, StockWorld.Today, 0);
                names[kid] = (r.FileDownloadName, r.FileContents);
            }
            catch (Exception ex) { errors.Enqueue(ex.GetType().Name + ": " + (ex.InnerException ?? ex).Message); }
        })).ToList();
        threads.ForEach(t => t.Start()); threads.ForEach(t => t.Join());

        using var check = file.NewContext();
        var numbers = check.Invoices.Where(i => kids.Contains((int)i.ChildId)).ToList();
        Assert.Empty(errors);
        Assert.Equal(Enumerable.Range(101, 8).Select(i => Yr + i.ToString("D6")), numbers.Select(i => i.InvoiceId).OrderBy(x => x));
        foreach (var i in numbers)   // the saved PDF is the one that family was given
        {
            Assert.EndsWith($"_{i.InvoiceId}.pdf", names[(int)i.ChildId].Name);
            Assert.Equal(names[(int)i.ChildId].Pdf, File.ReadAllBytes(Path.Combine(_host.ContentRootPath, i.PdfPath!)));
        }
    }

    [Theory]
    [InlineData("DOCTOR", false)]
    [InlineData("PA", false)]
    [InlineData("MANAGER", false)]
    [InlineData("SUPERADMIN", false)]
    [InlineData("PARENT", true)]
    [InlineData(null, true)]   // a parent whose token has died is still served in Log mode
    public void Only_the_parent_counts_as_a_parent_download(string? role, bool counts)
    {
        As("DOCTOR"); Issue();
        As(role); Redownload();
        using var db = w.NewContext();
        Assert.Equal(counts, db.Invoices.Any(i => i.ChildId == w.ChildId && i.ParentDownloadedAt != null));
    }
}
