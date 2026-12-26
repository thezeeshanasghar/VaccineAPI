using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using VaccineAPI.Models;
using VaccineAPI.Services;

namespace VaccineAPI
{
    // The one place that decides which brand a patient sees (APP_BRAND_RULES.md R1, R3).
    public static class PatientBrand
    {
        public static bool IsVaccinePk(long? doctorId) => doctorId == 1;

        // The parent has signed in to the Vaccine.pk app on a phone. A deleted app still counts until
        // its push token is cleaned up, so any link sent on the strength of this must also open in a browser.
        public static bool HasVaccinePkApp(Context db, long parentUserId) =>
            db.DeviceTokens.Any(t => t.RecipientType == "PARENT" && t.RecipientId == parentUserId
                                     && t.AppFlavor == PushService.VpkParentFlavor);
    }

    // Vaccine.pk reminder wording that leads with the parent app (ALERT_APP_LINK_SPEC.md v2).
    // Doctor 1 patients only; other doctors' messages are still written by the apps.
    public static class AlertText
    {
        public static string Day(DateTime d) => d.ToString("dd MMM yyyy", CultureInfo.InvariantCulture);

        // "Ali Raza's Influenza vaccine is due on 14 Feb 2027."
        public static string VaccineLine(string childName, IEnumerable<string> doseNames, DateTime date, DateTime today)
        {
            var doses = doseNames.Select(d => d.Trim()).Where(d => d != "").Distinct().ToList();
            bool past = date.Date < today.Date;
            return doses.Count == 1
                ? $"{childName.Trim()}'s {doses[0]} vaccine {(past ? "was" : "is")} due on {Day(date)}."
                : $"{childName.Trim()}'s vaccines {(past ? "were" : "are")} due on {Day(date)}: {string.Join(", ", doses)}.";
        }

        public static string FollowUpLine(string childName, DateTime date, DateTime today) =>
            $"{childName.Trim()}'s follow-up visit {(date.Date < today.Date ? "was" : "is")} on {Day(date)}.";

        // bold = WhatsApp's *...* marks; off for plain-text email.
        public static string WhatsApp(string line, bool followUp, string childName, string recordUrl, User? parent, bool hasApp, bool bold = true)
        {
            string B(string s) => bold ? "*" + s + "*" : s;
            string open = "Assalam o Alaikum, " + B(line) + "\n\n";
            string confirm = followUp ? "Please confirm your appointment.\n\n" : "";

            if (hasApp)
                return open + confirm
                    + "📱 " + B(followUp ? "Open it in your Vaccine.pk app:" : "Open it in your Vaccine.pk app and book a visit:")
                    + "\n" + recordUrl + "\n\nVaccine.pk";

            return open + confirm
                + "📱 " + B(followUp ? "See it in the free Vaccine.pk app:" : "Book it in the free Vaccine.pk app:")
                + "\n" + UserEmail.VaccinePkAppUrl + "\n\n"
                + "In the app you can:\n✅ Book a visit\n✅ See all your children's vaccines\n✅ Get a reminder before the next one\n\n"
                + B("Already installed, or on iPhone?") + " Open " + childName.Trim() + "'s record, no password needed (works for "
                + LinkLoginToken.ValidDays + " days):\n" + recordUrl + "\n\n"
                + "Sign-in ID: " + SignIn(parent) + "\n\nVaccine.pk";
        }

        // No emoji: they would cut an SMS part from 153 to 67 characters.
        public static string Sms(string line, string recordUrl, User? parent, bool hasApp) =>
            hasApp
                ? line + " Open it in your Vaccine.pk app: " + recordUrl
                : line + "\nVaccine.pk app: " + UserEmail.VaccinePkAppUrl + "\nRecord: " + recordUrl + "\nID: " + SignIn(parent);

        // ID is the mobile number without country code, as the sign-in page expects. That page starts on 92.
        private static string SignIn(User? parent)
        {
            string cc = new string((parent?.CountryCode ?? "").Where(char.IsDigit).ToArray());
            return (parent?.MobileNumber ?? "") + (cc == "" || cc == "92" ? "" : "\nCountry code: +" + cc)
                + "\nPassword: " + (parent?.Password ?? "");
        }
    }
}
