using System;
using System.Net;
using System.Collections.Generic;
using System.Linq;
using VaccineAPI.Models;
using VaccineAPI.ModelDTO;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;
using System.Text;
using System.Net.Http;
using System.Threading.Tasks;
using System.IO;


namespace VaccineAPI
{
    public class UserEmail
    {
        // Vaccine.pk parent app on Play. Doctor 1 patients only (ALERT_APP_LINK_SPEC.md).
        public const string VaccinePkAppUrl = "https://play.google.com/store/apps/details?id=vaccine.pk.app&referrer=utm_source%3Dalert";
        // Same app, tagged for registration installs (ALERT_APP_LINK_SPEC.md D6).
        public const string VaccinePkAppRegistrationUrl = "https://play.google.com/store/apps/details?id=vaccine.pk.app&referrer=utm_source%3Dregistration";

        // Same app, tagged for "Send app login" installs (SEND_APP_LOGIN_SPEC.md).
        public const string VaccinePkAppLoginUrl = "https://play.google.com/store/apps/details?id=vaccine.pk.app&referrer=utm_source%3Dapplogin";

        #region Parent Email

        public static string ParentEmail(Child child, string linkToken, string contentRootPath, Context db)
        {
            string honorific = child.Gender == "Girl" ? "Miss." : "Mr.";
            // The app claims only /child/... links, so this one can open in it (SEND_APP_LOGIN_SPEC.md F3).
            string openAppUrl = LinkLoginToken.ChildPageUrl("vaccine", child.Id, linkToken);
            // Owner 2026-12-24: show the real password, like the alert emails.
            string loginPassword = WebUtility.HtmlEncode(child.User?.Password ?? "");
            // Doctor 1 = Vaccine.pk (D7): Play button first; the one-tap sign-in link stays as a second link.
            bool isVaccinePk = PatientBrand.IsVaccinePk(child.Clinic?.Doctor?.Id);
            string poweredByLine = isVaccinePk
                ? @"<div style=""font-size:11.5px;color:#5B7480;margin-top:6px;"">Powered by Vaccine.pk</div>"
                : "";
            string actions = isVaccinePk
                ? $@"<a href=""{VaccinePkAppRegistrationUrl}"" style=""display:block;width:100%;box-sizing:border-box;text-align:center;background:#3B6FE0;color:#ffffff;font-weight:700;font-size:15px;padding:14px 20px;border-radius:9px;text-decoration:none;"">Get the Vaccine.pk app</a>
    <p style=""text-align:center;font-size:13px;margin:12px 0 0;""><a href=""{openAppUrl}"" style=""color:#3B6FE0;"">Or open your records in the browser</a></p>"
                : $@"<a href=""{openAppUrl}"" style=""display:block;width:100%;box-sizing:border-box;text-align:center;background:#3B6FE0;color:#ffffff;font-weight:700;font-size:15px;padding:14px 20px;border-radius:9px;text-decoration:none;"">Open app now</a>";

            string body = $@"
<div style=""font-family:-apple-system,Segoe UI,Roboto,Helvetica,Arial,sans-serif;max-width:600px;margin:0 auto;background:#ffffff;border:1px solid #DCE7E8;border-radius:14px;overflow:hidden;"">
  <div style=""padding:32px 32px 24px;text-align:center;border-bottom:1px solid #DCE7E8;"">
    <div style=""width:52px;height:52px;border-radius:50%;background:#DFF3EA;display:inline-flex;align-items:center;justify-content:center;margin:0 0 14px;"">
      <div style=""font-size:24px;color:#1E8E5A;"">&#10003;</div>
    </div>
    <h1 style=""font-size:20px;line-height:1.3;margin:0 0 6px;font-weight:700;color:#0E2A38;"">Registration confirmed</h1>
    <p style=""font-size:14.5px;color:#5B7480;margin:0;line-height:1.5;"">{honorific} {child.Name}, your account is active at {child.Clinic.Name}</p>
    {poweredByLine}
  </div>
  <div style=""padding:26px 32px 8px;"">
    <p style=""font-size:11.5px;font-weight:700;letter-spacing:0.07em;text-transform:uppercase;color:#5B7480;margin:0 0 12px;"">Sign in details</p>
    <table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"" style=""border:1px solid #DCE7E8;border-radius:10px;border-collapse:separate;overflow:hidden;"">
      <tr>
        <td style=""padding:12px 16px;font-size:13.5px;color:#5B7480;"">Mobile number</td>
        <td style=""padding:12px 16px;font-size:14.5px;font-weight:600;font-family:ui-monospace,Menlo,Consolas,monospace;text-align:right;"">{child.User.MobileNumber}</td>
      </tr>
      <tr>
        <td style=""padding:12px 16px;font-size:13.5px;color:#5B7480;border-top:1px solid #DCE7E8;"">Password</td>
        <td style=""padding:12px 16px;font-size:14.5px;font-weight:600;font-family:ui-monospace,Menlo,Consolas,monospace;text-align:right;border-top:1px solid #DCE7E8;"">{loginPassword}</td>
      </tr>
    </table>
    <p style=""font-size:12.5px;color:#5B7480;margin:12px 0 0;"">Keep these safe. You'll use them to log in.</p>
  </div>
  <div style=""padding:22px 32px 6px;"">
    <p style=""font-size:11.5px;font-weight:700;letter-spacing:0.07em;text-transform:uppercase;color:#5B7480;margin:0 0 12px;"">What you can do now</p>
    <div style=""border:1px solid #DCE7E8;border-radius:10px;padding:14px 16px;margin-bottom:10px;"">
      <div style=""font-size:14.5px;font-weight:700;color:#0E2A38;margin:0 0 2px;"">Book appointments</div>
      <div style=""font-size:13px;color:#5B7480;"">Schedule vaccinations in seconds — no phone calls needed.</div>
    </div>
    <div style=""border:1px solid #DCE7E8;border-radius:10px;padding:14px 16px;margin-bottom:10px;"">
      <div style=""font-size:14.5px;font-weight:700;color:#0E2A38;margin:0 0 2px;"">View vaccine records</div>
      <div style=""font-size:13px;color:#5B7480;"">Access complete history for you and your family.</div>
    </div>
    <div style=""border:1px solid #DCE7E8;border-radius:10px;padding:14px 16px;"">
      <div style=""font-size:14.5px;font-weight:700;color:#0E2A38;margin:0 0 2px;"">Track upcoming doses</div>
      <div style=""font-size:13px;color:#5B7480;"">Get reminders so you never miss an appointment.</div>
    </div>
  </div>
  <div style=""margin:26px 32px 30px;"">
    {actions}
  </div>
</div>";

            var sender = EmailSenderResolver.Resolve(child.Clinic?.Doctor, db);
            return SendEmail(child.Email, body, "Registration confirmed", isHtml: true, sender: sender);
        }

        // "Send app login" email. Returns null on success, else the reason.
        public static string AppLoginEmail(Child child, string linkToken, Context db)
        {
            string E(string s) => WebUtility.HtmlEncode(s ?? "");
            bool vpk = PatientBrand.IsVaccinePk(child.Clinic?.DoctorId);
            string title = AppLoginText.Name(child.Name) + "'s vaccination record";
            string recordUrl = E(LinkLoginToken.ChildPageUrl("vaccine", child.Id, linkToken));
            const string btn = "display:block;box-sizing:border-box;text-align:center;font-weight:700;font-size:15px;padding:14px 20px;border-radius:9px;text-decoration:none;margin:0 0 14px;";
            const string solid = btn + "background:#3563C9;color:#ffffff;border:1px solid #3563C9;";
            const string outline = btn + "background:#ffffff;color:#2D56B0;border:1px solid #3563C9;";
            const string text = "font-size:14.5px;line-height:1.5;margin:0 0 14px;";
            const string site = @"<a href=""https://client.vaccinationcentre.com"" style=""color:#2D56B0;"">client.vaccinationcentre.com</a>";

            string Row(string label, string value, bool first) => $@"
      <tr>
        <td style=""padding:12px 16px;font-size:13.5px;color:#526475;{(first ? "" : "border-top:1px solid #DCE7E8;")}"">{label}</td>
        <td style=""padding:12px 16px;font-size:14.5px;font-weight:700;text-align:right;{(first ? "" : "border-top:1px solid #DCE7E8;")}"">{E(value)}</td>
      </tr>";
            string cc = new string((child.User?.CountryCode ?? "").Where(char.IsDigit).ToArray());
            string rows = Row("ID", child.User?.MobileNumber, true)
                + (cc == "" || cc == "92" ? "" : Row("Country code", "+" + cc, false))
                + Row("Password", child.User?.Password, false);

            string clinicPhone = (child.Clinic?.PhoneNumber ?? "").Trim();
            string body = $@"
<div style=""font-family:-apple-system,Segoe UI,Roboto,Helvetica,Arial,sans-serif;max-width:600px;margin:0 auto;background:#ffffff;color:#0E2A38;border:1px solid #DCE7E8;border-radius:14px;padding:28px 24px;"">
  <h1 style=""font-size:21px;line-height:1.3;margin:0 0 {(vpk ? "6px" : "20px")};text-align:center;"">{E(title)}</h1>
  {(vpk ? @"<p style=""font-size:13px;color:#526475;margin:0 0 20px;text-align:center;"">Powered by Vaccine.pk</p>" : "")}
  {(vpk ? $@"<a href=""{E(VaccinePkAppLoginUrl)}"" style=""{solid}"">Get the Vaccine.pk app</a>" : "")}
  <a href=""{recordUrl}"" style=""{(vpk ? outline : solid)}"">Open the record</a>
  <p style=""{text}"">{(vpk ? "On Android, get the app first, then press Open the record. On iPhone, just press Open the record. No password needed." : "No password needed.")}</p>
  <p style=""{text}"">The record button works for {LinkLoginToken.ValidDays} days. After that, {(vpk ? "sign in to the app, or on iPhone at" : "sign in at")} {site}, with:</p>
  <table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"" style=""border:1px solid #DCE7E8;border-radius:10px;border-collapse:separate;overflow:hidden;margin:0 0 14px;"">{rows}
  </table>
  <p style=""font-size:13px;line-height:1.5;color:#526475;margin:0;"">This login shows every child registered {(vpk ? "with us " : "")}on this number. Please do not forward this email.{(clinicPhone == "" ? "" : "<br>Clinic: " + E(clinicPhone))}</p>
</div>";
            return SendEmail(child.Email.Trim(), body, title, isHtml: true, sender: EmailSenderResolver.Resolve(child.Clinic?.Doctor, db));
        }

        private static string BuildLogoImgTag(string monogramImagePath, string contentRootPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(monogramImagePath))
                    return "";

                string fullPath = Path.Combine(contentRootPath, monogramImagePath);
                if (!File.Exists(fullPath))
                    return "";

                string ext = Path.GetExtension(fullPath).TrimStart('.').ToLowerInvariant();
                string mime = ext switch
                {
                    "png" => "image/png",
                    "jpg" or "jpeg" => "image/jpeg",
                    "gif" => "image/gif",
                    "svg" => "image/svg+xml",
                    _ => "image/png"
                };

                string base64 = Convert.ToBase64String(File.ReadAllBytes(fullPath));
                return $@"<img src=""data:{mime};base64,{base64}"" alt=""Clinic logo"" style=""height:44px;width:44px;flex-shrink:0;"">";
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error embedding clinic logo in email: " + ex.Message);
                return "";
            }
        }



        public static void ParentAlertEmail(List<(string DoseName, DateTime Date)> dueDoses, Child child, string linkToken, string contentRootPath, Context db)
        {
            if (dueDoses.Count == 0) return;

            DateTime today = Pkt.NowWall().Date;
            string logoTag = BuildLogoImgTag(child.Clinic?.MonogramImage, contentRootPath);
            bool isVaccinePkBranded = PatientBrand.IsVaccinePk(child.Clinic?.Doctor?.Id);
            string poweredByLine = isVaccinePkBranded
                ? @"<div style=""font-size:11.5px;color:#5B7480;"">Powered by Vaccine.pk</div>"
                : "";

            var doseCardsBuilder = new StringBuilder();
            foreach (var dose in dueDoses)
            {
                bool overdue = dose.Date.Date < today;
                string cardBg = overdue ? "#FBF1EF" : "#EEF9F6";
                string cardBorder = overdue ? "#E7C9C3" : "#CDEBE3";
                string pillColor = overdue ? "#B84A3E" : "#2E9FB5";
                string statusLabel = overdue ? "Overdue" : "Due soon";
                string dateLabel = overdue ? "Was due" : "Due";
                doseCardsBuilder.Append($@"
    <div style=""border:1px solid {cardBorder};background:{cardBg};border-radius:10px;padding:13px 16px;display:flex;justify-content:space-between;align-items:center;gap:12px;margin-bottom:10px;"">
      <div>
        <div style=""font-size:14.5px;font-weight:700;color:#0E2A38;"">{dose.DoseName.Trim()}</div>
        <span style=""display:inline-block;font-size:10px;font-weight:700;letter-spacing:0.05em;text-transform:uppercase;padding:2px 7px;border-radius:20px;margin-top:3px;background:{pillColor}2E;color:{pillColor};"">{statusLabel}</span>
      </div>
      <div style=""font-size:13px;font-weight:700;text-align:right;color:{pillColor};"">{dateLabel}<br>{dose.Date:dd MMM yyyy}</div>
    </div>");
            }

            // Callers pass the doses the alert page lists for the picked day or range, so dates can differ;
            // each dose row above shows its own date and Due / Was due label.
            string doseCount = dueDoses.Count == 1 ? "1 vaccine" : dueDoses.Count + " vaccines";
            // "due today" only when every dose really is today; the alert page can send any picked day/range.
            bool allToday = dueDoses.All(d => d.Date.Date == today);
            string dueWord = allToday ? "due today" : "due";
            string headline = dueDoses.Count == 1
                ? $"{child.Name}'s vaccine is {dueWord}"
                : $"{doseCount} are {dueWord} for {child.Name}";

            // ID is the mobile number without country code: the parent login matches it exactly.
            string loginId = WebUtility.HtmlEncode(child.User?.MobileNumber ?? "");
            string loginPassword = WebUtility.HtmlEncode(child.User?.Password ?? "");
            string recordUrl = LinkLoginToken.ChildPageUrl("vaccine", child.Id, linkToken);
            // Vaccine.pk (ALERT_APP_LINK_SPEC.md v2): the app leads, then the record, then ID and password. A parent
            // who already has the app gets one button. Other doctors keep the record button first.
            bool hasApp = isVaccinePkBranded && PatientBrand.HasVaccinePkApp(db, child.UserId);
            const string mainBtn = "display:block;box-sizing:border-box;text-align:center;background:#3B6FE0;color:#ffffff;font-weight:700;font-size:15px;padding:14px 20px;border-radius:9px;text-decoration:none;";
            const string secondBtn = "display:block;box-sizing:border-box;text-align:center;background:#ffffff;color:#2D56B0;border:1px solid #3B6FE0;font-weight:700;font-size:15px;padding:13px 20px;border-radius:9px;text-decoration:none;";
            string actionBlock = hasApp
                ? $@"<a href=""{recordUrl}"" style=""{mainBtn}"">Open in your Vaccine.pk app and book</a>"
                : isVaccinePkBranded
                ? $@"<a href=""{VaccinePkAppUrl}"" style=""{mainBtn}"">Book it in the free Vaccine.pk app</a>
    <p style=""font-size:13.5px;color:#5B7480;margin:14px 0 18px;line-height:1.7;"">In the app you can:<br>&#10003; Book a visit<br>&#10003; See all your children's vaccines<br>&#10003; Get a reminder before the next one</p>
    <a href=""{recordUrl}"" style=""{secondBtn}"">Open {child.Name}'s record</a>
    <p style=""font-size:13px;color:#5B7480;margin:10px 0 14px;"">Already installed, or on iPhone? Use this button, no password needed. It works for {LinkLoginToken.ValidDays} days.</p>"
                : $@"<a href=""{recordUrl}"" style=""{mainBtn}"">View vaccination record</a>
    <p style=""font-size:13px;color:#5B7480;margin:14px 0 10px;"">Or sign in at <a href=""https://client.vaccinationcentre.com"" style=""color:#2E9FB5;font-weight:700;"">client.vaccinationcentre.com</a></p>";
            string intro = isVaccinePkBranded
                ? (hasApp ? "Open your app to see the details and book a visit." : "Get the app to see the details and book a visit.")
                : "Please confirm your appointment with the clinic to keep the schedule on track.";
            string contactLines = isVaccinePkBranded ? "" : $@"
    <p style=""margin:0;"">To reschedule or confirm this appointment, contact the clinic directly.</p>
    <p style=""margin-top:6px;"">&#128222; {child.Clinic.PhoneNumber}</p>";

            string credentials = hasApp ? "" : $@"<table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"" style=""border:1px solid #DCE7E8;border-radius:10px;border-collapse:separate;overflow:hidden;"">
      <tr>
        <td style=""padding:12px 16px;font-size:13.5px;color:#5B7480;"">ID</td>
        <td style=""padding:12px 16px;font-size:14.5px;font-weight:600;font-family:ui-monospace,Menlo,Consolas,monospace;text-align:right;"">{loginId}</td>
      </tr>
      <tr>
        <td style=""padding:12px 16px;font-size:13.5px;color:#5B7480;border-top:1px solid #DCE7E8;"">Password</td>
        <td style=""padding:12px 16px;font-size:14.5px;font-weight:600;font-family:ui-monospace,Menlo,Consolas,monospace;text-align:right;border-top:1px solid #DCE7E8;"">{loginPassword}</td>
      </tr>
    </table>";

            string body = $@"
<div style=""font-family:-apple-system,Segoe UI,Roboto,Helvetica,Arial,sans-serif;max-width:600px;margin:0 auto;background:#ffffff;border:1px solid #DCE7E8;border-radius:14px;overflow:hidden;"">
  <div style=""padding:26px 32px;border-bottom:1px solid #DCE7E8;display:flex;align-items:center;gap:14px;"">
    {logoTag}
    <div>
      <div style=""font-size:16px;font-weight:700;color:#0E2A38;"">{child.Clinic.Name}</div>
      {poweredByLine}
    </div>
  </div>
  <div style=""padding:32px 32px 8px;"">
    <p style=""font-size:12px;font-weight:700;letter-spacing:0.08em;text-transform:uppercase;color:#2E9FB5;margin:0 0 10px;"">Vaccination reminder</p>
    <h1 style=""font-size:21px;line-height:1.4;margin:0 0 6px;font-weight:700;color:#0E2A38;"">{headline}</h1>
    <p style=""font-size:14.5px;color:#5B7480;margin:0 0 24px;line-height:1.6;"">{intro}</p>
  </div>
  <div style=""margin:0 32px 24px;"">
    {doseCardsBuilder}
  </div>
  <div style=""margin:0 32px 24px;"">
    {actionBlock}
    {credentials}
  </div>
  <hr style=""border:none;border-top:1px solid #DCE7E8;margin:0 32px;"">
  <div style=""padding:20px 32px 28px;font-size:12px;color:#5B7480;line-height:1.7;"">
    <p style=""font-weight:700;color:#0E2A38;font-size:13px;margin:0 0 4px;"">{child.Clinic.Name}</p>{contactLines}
  </div>
</div>";

            string subject = dueDoses.Count == 1
                ? $"{child.Name} has a vaccine due today — {child.Clinic.Name}"
                : $"{child.Name} has {doseCount} due today — {child.Clinic.Name}";

            // "due today" only when true. Other doctors' subject is unchanged.
            if (isVaccinePkBranded) subject = $"{headline} — {child.Clinic.Name}";

            var sender = EmailSenderResolver.Resolve(child.Clinic?.Doctor, db);
            SendEmail(child.Email, body, subject, isHtml: true, sender: sender);
        }

        // milestoneNote: optional short line noting a real, currently-pending dose that falls
        // on/near this birthday — never fabricated. Callers decide what counts as "near" by
        // querying Schedule the same way the due-alert does (IsDone/IsSkip false, real Date
        // match); this method only renders whatever line it's given, or omits the row entirely
        // when milestoneNote is null so a birthday with no real milestone never shows one.
        public static void BirthdayEmail(Child child, int age, string ordinalSuffix, string milestoneNote, string contentRootPath, Context db)
        {
            string logoTag = BuildLogoImgTag(child.Clinic?.MonogramImage, contentRootPath);
            bool isVaccinePkBranded = child.Clinic?.Doctor?.Id == 1;
            string poweredByLine = isVaccinePkBranded
                ? @"<div style=""font-size:11.5px;color:#5B7480;"">Powered by Vaccine.pk</div>"
                : "";

            string milestoneBlock = string.IsNullOrWhiteSpace(milestoneNote) ? "" : $@"
    <div style=""border:1px solid #CDEBE3;background:#EEF9F6;border-radius:10px;padding:13px 16px;margin-top:18px;"">
      <div style=""font-size:13px;color:#0E2A38;line-height:1.6;"">{milestoneNote}</div>
    </div>";

            string body = $@"
<div style=""font-family:-apple-system,Segoe UI,Roboto,Helvetica,Arial,sans-serif;max-width:600px;margin:0 auto;background:#ffffff;border:1px solid #DCE7E8;border-radius:14px;overflow:hidden;"">
  <div style=""padding:26px 32px;border-bottom:1px solid #DCE7E8;display:flex;align-items:center;gap:14px;"">
    {logoTag}
    <div>
      <div style=""font-size:16px;font-weight:700;color:#0E2A38;"">{child.Clinic.Name}</div>
      {poweredByLine}
    </div>
  </div>
  <div style=""padding:32px 32px 8px;"">
    <p style=""font-size:12px;font-weight:700;letter-spacing:0.08em;text-transform:uppercase;color:#2E9FB5;margin:0 0 10px;"">&#127881; Happy birthday</p>
    <h1 style=""font-size:21px;line-height:1.4;margin:0 0 6px;font-weight:700;color:#0E2A38;"">Happy {age}{ordinalSuffix} birthday, {child.Name}!</h1>
    <p style=""font-size:14.5px;color:#5B7480;margin:0 0 4px;line-height:1.6;"">Wishing {child.Name} a day filled with joy, laughter, and wonderful memories — from all of us at {child.Clinic.Name}.</p>
    {milestoneBlock}
  </div>
  <hr style=""border:none;border-top:1px solid #DCE7E8;margin:24px 32px 0;"">
  <div style=""padding:20px 32px 28px;font-size:12px;color:#5B7480;line-height:1.7;"">
    <p style=""margin:0;"">This is an automated birthday wish. For any medical queries, please contact the clinic directly.</p>
    <p style=""margin-top:6px;"">&#128222; {child.Clinic.PhoneNumber}</p>
  </div>
</div>";

            string subject = $"Happy {age}{ordinalSuffix} Birthday, {child.Name}! \U0001F389";

            var sender = EmailSenderResolver.Resolve(child.Clinic?.Doctor, db);
            SendEmail(child.Email, body, subject, isHtml: true, sender: sender);
        }

        public static void DoctorForgotPassword(Doctor doctor, Context db)
        {
            string body = ""
                   + "Hi " + "<b>" + doctor.DisplayName + "</b>, <br />"
                   + "Your password is <b>" + doctor.User.Password + "</b>";

            var sender = EmailSenderResolver.Resolve(doctor, db);
            SendEmail(doctor.Email, body, sender: sender);
        }



        public static void ParentForgotPassword(Child child, Context db)
        {
            string body = ""
                   + "Hi " + "<b>" + child.Name + "</b>, <br />"
                   + "Your password is <b>" + child.User.Password + "</b>";

            var doctor = db.Clinics.Where(c => c.Id == child.ClinicId).Select(c => c.Doctor).FirstOrDefault();
            var sender = EmailSenderResolver.Resolve(doctor, db);
            SendEmail(child.Email, body, sender: sender);
        }


        public static void PaForgotPassword(PersonalAssistant pa, Context db)
        {
            string body = ""
                   + "Hi " + "<b>" + pa.Name + "</b>, <br />"
                   + "Your password is <b>" + pa.User.Password + "</b>";

            var doctor = db.Doctors.FirstOrDefault(d => d.Id == pa.DoctorId);
            var sender = EmailSenderResolver.Resolve(doctor, db);
            SendEmail(pa.Email, body, sender: sender);
        }

        public static void ManagerForgotPassword(Manager manager, Context db)
        {
            string body = ""
                   + "Hi " + "<b>" + manager.Name + "</b>, <br />"
                   + "Your password is <b>" + manager.User.Password + "</b>";

            var doctor = db.Doctors.FirstOrDefault(d => d.Id == manager.DoctorId);
            var sender = EmailSenderResolver.Resolve(doctor, db);
            SendEmail(manager.Email, body, sender: sender);
        }

        public static void PersonalAssistantLoginDetails(PersonalAssistant pa, string password, Context db)
        {
            string body = ""
                   + "Hello " + pa.Name + "\n\n"
                   + "You have been registered as a Personal Assistant in the Vaccination Centre system.\n\n"
                   + "Your login details are:\n"
                   + "Mobile Number: " + pa.User.MobileNumber + "\n"
                   + "Password: " + password + "\n\n"
                   + "Please login at: https://doctor.vaccinationcentre.com/loginpa\n\n"
                   + "Regards,\n"
                   + "Vaccination Centre Team";

            var doctor = db.Doctors.FirstOrDefault(d => d.Id == pa.DoctorId);
            var sender = EmailSenderResolver.Resolve(doctor, db);
            SendEmail(pa.Email, body, "Your Personal Assistant Account Details", sender: sender);
        }

        public static void AgentLoginDetails(Agent agent, string password, Context db)
        {
            string body = ""
                + "Hello " + agent.Name + ",\n\n"
                + "You have been registered as a Referring Agent at Vaccination Centre.\n\n"
                + "Your login details for the VacAgent app are:\n"
                + "Login ID (Phone): " + agent.PhoneNumber + "\n"
                + "Password: " + password + "\n"
                + "Agent Code: " + agent.AgentCode + "\n\n"
                + "Regards,\n"
                + "Vaccination Centre Team";

            var sender = EmailSenderResolver.Resolve(null, db);
            SendEmail(agent.Email, body, "Your VacAgent Login Details", sender: sender);
        }

        #endregion

        // Sender credentials resolved by the caller (via EmailSenderResolver) — either a
        // doctor's own SMTP settings (when AllowOwnEmail is on and configured) or the
        // app-wide default (info@vaccinationcentre.com). SendEmail itself does no DB work.
        public class SmtpSender
        {
            public string Host { get; set; } = "";
            public int Port { get; set; }
            public bool UseSsl { get; set; }
            public string Username { get; set; } = "";
            public string Password { get; set; } = "";
            public string FromEmail { get; set; } = "";
            public string FromName { get; set; } = "";
        }

        // Returns a diagnostic string describing the outcome (null on success) — callers
        // that don't care can ignore the return value, same as before this was added.
        public static string SendEmail(string userEmail, string body, string subject = "vaccinationcentre.com", bool isHtml = false, SmtpSender sender = null)
        {
            if (string.IsNullOrWhiteSpace(userEmail))
            {
                return "SendEmail: userEmail was null/empty";
            }
            if (sender == null || string.IsNullOrWhiteSpace(sender.Host))
            {
                return "SendEmail: no SMTP sender configured";
            }

            try
            {
                using (var client = new System.Net.Mail.SmtpClient(sender.Host, sender.Port))
                {
                    client.Credentials = new System.Net.NetworkCredential(sender.Username, sender.Password);
                    client.EnableSsl = sender.UseSsl;
                    client.Timeout = 15000;

                    using (var message = new System.Net.Mail.MailMessage())
                    {
                        message.From = new System.Net.Mail.MailAddress(sender.FromEmail, string.IsNullOrWhiteSpace(sender.FromName) ? sender.FromEmail : sender.FromName);
                        message.To.Add(userEmail);
                        message.Subject = subject;
                        message.Body = body;
                        message.IsBodyHtml = isHtml;

                        client.Send(message);
                    }
                }
                return null;
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error sending email: " + ex.Message);
                // Do not rethrow: email failures must not break API workflows.
                return "SendEmail: " + ex.GetType().Name + ": " + ex.Message;
            }
        }
    }
}