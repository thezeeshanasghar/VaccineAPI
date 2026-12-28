using System;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;

namespace VaccineAPI
{
    // The rule for every key this API signs with: real, private, and never a placeholder.
    public static class SigningKeys
    {
        public static bool IsGood(string? key) =>
            !string.IsNullOrWhiteSpace(key) && key.Length >= 32 && !key.Contains("CHANGE_ME", StringComparison.OrdinalIgnoreCase);

        // Used only when no good key is configured: links then stop working at the next start, but nobody can forge one.
        private static readonly Lazy<string> RandomLinkKey = new(() =>
        {
            Console.Error.WriteLine("[AUTH] LinkLoginSecret is missing or too short. Using a random key for this process; " +
                                    "sign-in links stop working on every restart. login_key.sh creates one on the server.");
            return Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        });

        // Signs the one-tap links that sign a parent (LinkLoginToken) or an assistant (PaAssignmentLinkToken) in.
        // Lives in the server's .env as LINK_LOGIN_SECRET, never in this repository.
        public static string Link(IConfiguration config)
        {
            string? key = config["LinkLogin:Secret"] ?? Environment.GetEnvironmentVariable("LinkLoginSecret");
            return IsGood(key) ? key! : RandomLinkKey.Value;
        }
    }
}
