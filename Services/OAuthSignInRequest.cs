using System;
using System.Security.Cryptography;
using System.Text;

namespace XboxDiscordPresence.Services
{
    /// <summary>One-time values for a single sign-in: an OAuth state and a PKCE verifier/challenge pair.</summary>
    public sealed record OAuthSignInRequest(string State, string CodeVerifier, string CodeChallenge)
    {
        public static OAuthSignInRequest Create()
        {
            string verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
            return new OAuthSignInRequest(Base64Url(RandomNumberGenerator.GetBytes(16)), verifier, ChallengeFor(verifier));
        }

        public static string ChallengeFor(string verifier) =>
            Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        private static string Base64Url(byte[] bytes) =>
            Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
