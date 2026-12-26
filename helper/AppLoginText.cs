using System.Globalization;
using VaccineAPI.Models;

namespace VaccineAPI
{
    // Wording of "Send app login" (SEND_APP_LOGIN_SPEC.md). The apps only show it, so it cannot differ between them.
    public static class AppLoginText
    {
        public static string Name(string childName) =>
            CultureInfo.InvariantCulture.TextInfo.ToTitleCase((childName ?? "").Trim().ToLowerInvariant());

        public static string WhatsApp(string childName, string recordUrl, User? parent, bool vaccinePk, string? clinicPhone)
        {
            string open = "Assalam o Alaikum, here is " + Name(childName) + "'s vaccination record.\n\n";
            string signIn = "ID: " + AlertText.SignIn(parent) + "\n\n";
            string end = "Please do not forward this message."
                + (string.IsNullOrWhiteSpace(clinicPhone) ? "" : "\n\nClinic: " + clinicPhone.Trim());

            if (vaccinePk)
                return open
                    + "1. On Android, first get the Vaccine.pk app:\n" + UserEmail.VaccinePkAppLoginUrl + "\n\n"
                    + "2. Then tap here to open the record, no password needed:\n" + recordUrl + "\n\n"
                    + "On iPhone, just tap link 2.\n\n"
                    + "Link 2 works for " + LinkLoginToken.ValidDays + " days. After that, sign in to the app, or on iPhone at client.vaccinationcentre.com:\n"
                    + signIn
                    + "This login shows every child registered with us on this number. " + end;

            return open
                + "Tap here to open it, no password needed:\n" + recordUrl + "\n\n"
                + "This link works for " + LinkLoginToken.ValidDays + " days. After that, sign in at client.vaccinationcentre.com:\n"
                + signIn
                + "This login shows every child registered on this number. " + end;
        }
    }
}
