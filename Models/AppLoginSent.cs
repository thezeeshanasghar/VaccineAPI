using System;
using System.ComponentModel.DataAnnotations.Schema;

namespace VaccineAPI.Models
{
    // One "Send app login" by staff (SEND_APP_LOGIN_SPEC.md). A table of its own, not columns on childs, so the
    // API keeps working if it is deployed before add_app_login_sent.sql is run. Never holds the text or password.
    [Table("apploginsent")]
    public class AppLoginSent
    {
        public const string WhatsApp = "whatsapp";
        public const string Email = "email";

        public long Id { get; set; }
        public long ChildId { get; set; }
        public string Channel { get; set; } = "";
        public DateTime SentAt { get; set; } = DateTime.UtcNow;
        public long SentByUserId { get; set; }
    }
}
