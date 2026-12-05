using System.Security.Cryptography;
using System.Text;

namespace cartservice
{
    /// <summary>
    /// What logs and spans show instead of a <c>user_id</c> (OB-13). For an anonymous visitor that value is the session cookie,
    /// which the frontend treats as a credential, and the service cannot tell it from an account id, so every value is treated
    /// the same way. The first 8 hex characters of its SHA-256, as <c>sessionFingerprint</c> in the frontend and
    /// checkout-service, so the lines of one visitor still join.
    /// </summary>
    public static class SessionFingerprint
    {
        public static string Of(string id)
        {
            ArgumentNullException.ThrowIfNull(id);
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)).AsSpan(0, 4));
        }
    }
}
