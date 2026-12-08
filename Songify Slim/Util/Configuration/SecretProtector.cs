using System;
using System.Security.Cryptography;
using System.Text;
using Songify_Slim.Util.General;

namespace Songify_Slim.Util.Configuration;

/// <summary>
/// Encrypts secrets for storage in config files with Windows DPAPI (current user).
/// Protected values carry a prefix, so plaintext written by older versions is still readable.
/// </summary>
internal static class SecretProtector
{
    private const string Prefix = "dpapi:";

    public static bool IsProtected(string value) =>
        value != null && value.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>Returns an empty string when encryption fails: a secret is never written as plaintext.</summary>
    public static string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText))
            return "";

        try
        {
            byte[] encrypted = ProtectedData.Protect(
                Encoding.UTF8.GetBytes(plainText), null, DataProtectionScope.CurrentUser);
            return Prefix + Convert.ToBase64String(encrypted);
        }
        catch (CryptographicException ex)
        {
            Logger.Error(LogSource.Core, "Could not encrypt a secret. It was not saved.", ex);
            return "";
        }
    }

    /// <summary>
    /// Returns legacy plaintext unchanged, and an empty string when the value belongs to
    /// another Windows user or PC.
    /// </summary>
    public static string Unprotect(string stored)
    {
        if (!IsProtected(stored))
            return stored;

        try
        {
            byte[] decrypted = ProtectedData.Unprotect(
                Convert.FromBase64String(stored[Prefix.Length..]), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(decrypted);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            Logger.Warning(LogSource.Core,
                "Could not decrypt a saved secret (different Windows user or PC?). The account has to be linked again.");
            return "";
        }
    }
}
