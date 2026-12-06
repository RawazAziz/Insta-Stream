using System;
using System.Security.Cryptography;
using System.Text;

namespace InstaStream.Core.Domain;

/// <summary>
/// Protects sensitive streaming credentials (e.g. RTMP/SRT stream keys) using Windows DPAPI.
/// Secrets are never stored or logged in plain text.
/// </summary>
public static class StreamCredentialProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("InstaStream-Credential-v1");

    /// <summary>
    /// Encrypts a plain-text stream secret using Windows Data Protection API (CurrentUser).
    /// </summary>
    public static string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return string.Empty;

        try
        {
            var plainBytes = Encoding.UTF8.GetBytes(plainText);
            var cipherBytes = ProtectedData.Protect(plainBytes, Entropy, DataProtectionScope.CurrentUser);
            return "ENC:" + Convert.ToBase64String(cipherBytes);
        }
        catch (Exception ex)
        {
            AppLog.Error("CredentialProtector", "Windows DPAPI encryption failed; refusing plaintext fallback.", ex);
            throw new CryptographicException("Unable to encrypt stream key using Windows DPAPI.", ex);
        }
    }

    /// <summary>
    /// Decrypts a protected stream secret.
    /// </summary>
    public static string Unprotect(string cipherText)
    {
        if (string.IsNullOrEmpty(cipherText)) return string.Empty;

        if (cipherText.StartsWith("ENC:", StringComparison.Ordinal))
        {
            try
            {
                var base64 = cipherText.Substring(4);
                var cipherBytes = Convert.FromBase64String(base64);
                var plainBytes = ProtectedData.Unprotect(cipherBytes, Entropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(plainBytes);
            }
            catch
            {
                return string.Empty;
            }
        }

        if (cipherText.StartsWith("OBF:", StringComparison.Ordinal))
        {
            try
            {
                var base64 = cipherText.Substring(4);
                var plainBytes = Convert.FromBase64String(base64);
                return Encoding.UTF8.GetString(plainBytes);
            }
            catch
            {
                return string.Empty;
            }
        }

        // Backward-compatible passthrough for unprefixed legacy secrets
        return cipherText;
    }

    /// <summary>
    /// Returns true if the string is already encrypted.
    /// </summary>
    public static bool IsProtected(string value)
    {
        return !string.IsNullOrEmpty(value) && (value.StartsWith("ENC:") || value.StartsWith("OBF:"));
    }
}
