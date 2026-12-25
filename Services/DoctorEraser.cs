using System;
using System.Linq;
using VaccineAPI.Models;

namespace VaccineAPI.Services
{
    // Erases a doctor's personal details and closes sign-in for them and their staff. Patients, clinics,
    // invoices and stock history stay. Spec: DOCTOR_SIGNUP_DELETE_SPEC.md section 6. Caller saves.
    public static class DoctorEraser
    {
        public const string ErasedName = "Former doctor";
        public const string ErasedMobilePrefix = "deleted-";

        public static void Erase(Context db, Doctor doctor, User user)
        {
            string mobile = user.MobileNumber;
            string cc = user.CountryCode;

            doctor.FirstName = ErasedName;
            doctor.DisplayName = ErasedName;
            doctor.Email = "";
            doctor.PMDC = "";
            doctor.PhoneNo = "";
            doctor.ShowPhone = false;
            doctor.ShowMobile = false;
            doctor.Qualification = null;
            doctor.AdditionalInfo = "";
            doctor.ProfileImage = "Resources/Images/avatar.png";
            doctor.ValidUpto = null;
            doctor.AllowOwnWebsite = false;
            doctor.WebsiteUrl = null;
            doctor.AllowOwnEmail = false;
            doctor.SmtpHost = null;
            doctor.SmtpPort = null;
            doctor.SmtpUseSsl = false;
            doctor.SmtpUsername = null;
            doctor.SmtpPassword = null;
            doctor.SmtpFromEmail = null;
            doctor.SmtpFromName = null;

            user.MobileNumber = ErasedMobilePrefix + doctor.Id;
            CloseSignIn(user);

            foreach (var clinic in db.Clinics.Where(c => c.DoctorId == doctor.Id).ToList())
            {
                clinic.IsOnline = false;
                if (PhoneRules.Check(cc, clinic.PhoneNumber, out var norm) == null && norm == mobile)
                    clinic.PhoneNumber = "";
            }

            var pas = db.PersonalAssistant.Where(p => p.DoctorId == doctor.Id).ToList();
            var managers = db.Manager.Where(m => m.DoctorId == doctor.Id).ToList();
            foreach (var p in pas) p.IsActive = false;
            foreach (var m in managers) m.IsActive = false;
            var staffUserIds = pas.Select(p => p.UserId).Concat(managers.Select(m => m.UserId)).ToList();
            foreach (var u in db.Users.Where(u => staffUserIds.Contains(u.Id)).ToList())
                u.SecurityStamp = Guid.NewGuid().ToString();

            var paIds = pas.Select(p => p.Id).ToList();
            db.DeviceTokens.RemoveRange(db.DeviceTokens.Where(d =>
                (d.RecipientType == "DOCTOR" && d.RecipientId == doctor.Id)
                || (d.RecipientType == "PA" && paIds.Contains(d.RecipientId))));
        }

        private static void CloseSignIn(User u)
        {
            u.Password = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            u.SecurityStamp = Guid.NewGuid().ToString();
        }
    }
}
