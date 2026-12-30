using iTextSharp.text.pdf;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using VaccineAPI.Controllers;
using VaccineAPI.Models;
using VaccineAPI.Tests.Infrastructure;
using Xunit;

namespace VaccineAPI.Tests.Cases;

/// <summary>Every patient PDF carries the MR number (owner, 2026-12-30). PDF_DUMP_DIR writes each one out to look at.</summary>
[Collection("AuthStatics")]
public class MrNumberOnEveryPdfTests : IDisposable
{
    private const int Mr = 12345, OtherMr = 12346;   // same patient data, only the number differs
    private readonly IHttpContextAccessor? _saved = AuthContext.Accessor;
    private readonly StockWorld w = new();
    private readonly Host _host = new();

    private sealed class Host : Microsoft.AspNetCore.Hosting.IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "VaccineAPI.Tests";
        public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
        public string WebRootPath { get; set; } = Path.GetTempPath();
        public string EnvironmentName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = Directory.CreateTempSubdirectory("mrpdf").FullName;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    public MrNumberOnEveryPdfTests()
    {
        var http = new DefaultHttpContext();
        http.Items["auth.identity"] = new AuthIdentity { UserId = 1, Role = "DOCTOR" };
        AuthContext.Accessor = new HttpContextAccessor { HttpContext = http };

        var logo = Path.Combine(AppContext.BaseDirectory, "Resources", "Images", "Vaccine.pdflogo.png");
        if (File.Exists(logo)) File.Copy(logo, Path.Combine(_host.ContentRootPath, "logo.png"));

        using var db = w.NewContext();
        db.BypassInventoryWriterCheck = true;
        var d = db.Doctors.First();
        d.DisplayName = "Dr Sample Doctor"; d.AdditionalInfo = "MBBS, RMP, FCPS (PGT), PGPN (Boston)\nVaccinology Course(Japan), DHPE(NUMS)\nCertificate in Vaccines CDC (USA)\nVaccinology Course ( Sweden)";
        var cl = db.Clinics.First(x => x.Id == w.ClinicA);
        cl.Name = "Sample Clinic"; cl.RegNo = "REG-1"; cl.MonogramImage = "logo.png"; cl.Address = "Main Road, Islamabad"; cl.PhoneNumber = "+920000000000";
        db.Vaccines.First().Name = "Typhoid"; db.Brands.First().Name = "TYPBAR";
        db.Doses.First(x => x.Id == w.Dose1Id).Name = "Typhoid 1";
        db.Doses.First(x => x.Id == w.Dose2Id).Name = "Typhoid 2";
        var kid = db.Childs.First(x => x.Id == w.ChildId);
        foreach (var id in new[] { Mr, OtherMr })
        {
            db.Childs.Add(new Child { Id = id, Name = "Muhammad Abdullah Sample Patient", FatherName = "Sample Father", City = "Islamabad", CNIC = "", Email = "",
                Nationality = "Pakistani", Gender = "Boy", Type = "special", DOB = new DateTime(2023, 1, 15), ClinicId = w.ClinicA, UserId = kid.UserId });
            db.Schedules.Add(new Schedule { ChildId = id, DoseId = w.Dose1Id, Date = StockWorld.Today, GivenDate = StockWorld.Today, IsDone = true, BrandId = w.BrandId, Amount = 2500 });
            db.Schedules.Add(new Schedule { ChildId = id, DoseId = w.Dose2Id, Date = StockWorld.Today.AddYears(3) });
            db.FollowUps.Add(new FollowUp { ChildId = id, DoctorId = w.DoctorId, CurrentVisitDate = StockWorld.Today, Disease = "Flu", Weight = 14, Height = 95 });
        }
        db.SaveChanges();
    }

    public void Dispose() { AuthContext.Accessor = _saved; w.Dispose(); Directory.Delete(_host.ContentRootPath, true); }

    private byte[] Make(string doc, int id)
    {
        using var db = w.NewContext();
        var cc = new ControllerContext { HttpContext = new DefaultHttpContext() };
        var c = new ChildController(db, null!, _host, new ConfigurationBuilder().Build()) { ControllerContext = cc };
        IActionResult r = doc switch
        {
            "regular" => c.DownloadSchedulePDF(id),
            "custom_portrait_all" => c.DownloadCustomPDF(id, true),
            "custom_portrait_given" => c.DownloadCustomPDF(id, false),
            "custom_portrait_qr" => c.ViewCustomPDF(id),
            "custom_landscape" => c.DownloadCustomLandscapePDF(id),
            "travel" => c.GenerateTravelPdf(id),
            "pid" => c.GeneratePIDPdf(id),
            "card_front" => c.ImmunizationCardFront(id),
            "card_by_vaccine" => c.ImmunizationCardVaccineWise(id),
            "card_by_age" => c.ImmunizationCardAgeWise(id),
            "invoice" => c.DownloadInvoicePDFUpdated(id, StockWorld.Today, StockWorld.Today, 1800),
            "follow_up" => new FollowUpController(db, null!, _host, new ConfigurationBuilder().Build()) { ControllerContext = cc }.GenerateFollowUpPdf(id),
            _ => throw new ArgumentException(doc)
        };
        byte[] b;
        if (r is FileContentResult f) b = f.FileContents;
        else { using var ms = new MemoryStream(); Assert.IsType<FileStreamResult>(r).FileStream.CopyTo(ms); b = ms.ToArray(); }
        var dir = Environment.GetEnvironmentVariable("PDF_DUMP_DIR");
        if (id == Mr && !string.IsNullOrEmpty(dir)) File.WriteAllBytes(Path.Combine(dir, doc + ".pdf"), b);
        return b;
    }

    private static string Drawn(byte[] pdf)
    {
        var r = new PdfReader(pdf);
        return string.Concat(Enumerable.Range(1, r.NumberOfPages).Select(p => System.Text.Encoding.Latin1.GetString(r.GetPageContent(p))));
    }

    // Built-in fonts: the printed words can be read back.
    [Theory]
    [InlineData("regular", "MR No: 12345")]
    [InlineData("custom_portrait_all", "MR No: 12345")]
    [InlineData("custom_portrait_given", "MR No: 12345")]
    [InlineData("custom_portrait_qr", "MR No: 12345")]
    [InlineData("invoice", "MR No: 12345")]
    [InlineData("follow_up", "MR No : 12345")]
    [InlineData("pid", "MR # 12345")]
    public void Prints_the_mr_number(string doc, string expected) => Assert.Contains(expected, Drawn(Make(doc, Mr)));

    // Embedded fonts: the words cannot be read back, so two patients who differ only in their number must print differently.
    [Theory]
    [InlineData("custom_landscape")]
    [InlineData("travel")]
    [InlineData("card_front")]
    [InlineData("card_by_vaccine")]
    [InlineData("card_by_age")]
    public void Prints_something_that_depends_on_the_mr_number(string doc) => Assert.NotEqual(Drawn(Make(doc, Mr)), Drawn(Make(doc, OtherMr)));

    // The cards are nearly full: nothing may spill onto a second page, even with a name on two lines.
    [Theory]
    [InlineData("card_front")]
    [InlineData("card_by_vaccine")]
    [InlineData("card_by_age")]
    [InlineData("invoice")]
    [InlineData("follow_up")]
    public void Stays_on_one_page(string doc) => Assert.Equal(1, new PdfReader(Make(doc, Mr)).NumberOfPages);
}
