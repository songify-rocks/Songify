using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Songify_Slim.Util.General;

namespace Songify_Slim.Util.Configuration;

/// <summary>Seam over Windows DPAPI so tests can make each scope fail.</summary>
internal interface IDpapi
{
    byte[] Protect(byte[] data, byte[] entropy, DataProtectionScope scope);
    byte[] Unprotect(byte[] data, byte[] entropy, DataProtectionScope scope);
}

internal sealed class WindowsDpapi : IDpapi
{
    public byte[] Protect(byte[] data, byte[] entropy, DataProtectionScope scope) =>
        ProtectedData.Protect(data, entropy, scope);

    public byte[] Unprotect(byte[] data, byte[] entropy, DataProtectionScope scope) =>
        ProtectedData.Unprotect(data, entropy, scope);
}

/// <summary>Which encryption Songify had to use for secrets in this session. Higher is weaker.</summary>
internal enum SecretFallbackLevel
{
    /// <summary>DPAPI for the current Windows user.</summary>
    None = 0,

    /// <summary>DPAPI for this PC: any local user or process here can decrypt.</summary>
    LocalMachine = 1,

    /// <summary>AES-256-GCM with a random key file outside the Songify folder.</summary>
    KeyFile = 2,

    /// <summary>Nothing worked. Secrets are kept in memory only and do not survive a restart.</summary>
    Unavailable = 3
}

/// <summary>
/// Encrypts secrets for storage in config files. Never writes plaintext. Tries, in order:
/// <list type="number">
/// <item><c>dpapi:</c> DPAPI CurrentUser.</item>
/// <item><c>dpapim:</c> DPAPI LocalMachine with app-specific entropy, when the user's master key is broken.</item>
/// <item><c>aes1:</c> AES-256-GCM with a random key in <c>%LOCALAPPDATA%\Songify\secret.key</c>, when DPAPI fails completely.</item>
/// </list>
/// Values without a prefix are legacy: unprefixed DPAPI CurrentUser base64 (old SongifyApiKey) or plaintext.
/// </summary>
internal static class SecretProtector
{
    private const string UserPrefix = "dpapi:";
    private const string MachinePrefix = "dpapim:";
    private const string AesPrefix = "aes1:";

    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private static readonly byte[] MachineEntropy = Encoding.UTF8.GetBytes("Songify.Secrets.v1");

    // Every DPAPI blob starts with version 1 and the provider GUID df9d8cd0-1501-11d1-8c7a-00c04fc297eb.
    private static readonly byte[] DpapiBlobHeader =
        [0x01, 0x00, 0x00, 0x00, 0xD0, 0x8C, 0x9D, 0xDF, 0x01, 0x15, 0xD1, 0x11, 0x8C, 0x7A, 0x00, 0xC0, 0x4F, 0xC2, 0x97, 0xEB];

    private static readonly object Gate = new();
    private static readonly HashSet<string> LoggedOnce = [];

    private static IDpapi _dpapi = new WindowsDpapi();
    private static string _keyFilePath = DefaultKeyFilePath();
    private static bool? _currentUserWorks;
    private static bool? _localMachineWorks;
    private static byte[] _key;
    private static SecretFallbackLevel _fallback = SecretFallbackLevel.None;

    /// <summary>Raised once per session for each new (weaker) fallback level that was needed to save a secret.</summary>
    public static event Action<SecretFallbackLevel> FallbackUsed;

    /// <summary>The weakest method that was needed in this session.</summary>
    public static SecretFallbackLevel CurrentFallback
    {
        get { lock (Gate) return _fallback; }
    }

    /// <summary>For tests: replaces DPAPI.</summary>
    internal static IDpapi Dpapi
    {
        get => _dpapi;
        set { lock (Gate) { _dpapi = value ?? new WindowsDpapi(); ResetState(); } }
    }

    /// <summary>For tests: where the AES key is kept.</summary>
    internal static string KeyFilePath
    {
        get => _keyFilePath;
        set { lock (Gate) { _keyFilePath = value ?? DefaultKeyFilePath(); _key = null; } }
    }

    /// <summary>For tests: replaces <see cref="Logger"/>.</summary>
    internal static Action<string, Exception> LogSink { get; set; }

    /// <summary>For tests: forget everything learned in this session.</summary>
    internal static void ResetState()
    {
        lock (Gate)
        {
            _currentUserWorks = null;
            _localMachineWorks = null;
            _key = null;
            _fallback = SecretFallbackLevel.None;
            LoggedOnce.Clear();
        }
    }

    public static bool IsProtected(string value) =>
        value != null && (value.StartsWith(UserPrefix, StringComparison.Ordinal)
                          || value.StartsWith(MachinePrefix, StringComparison.Ordinal)
                          || value.StartsWith(AesPrefix, StringComparison.Ordinal));

    /// <summary>
    /// True when a stored value should be written again: it is legacy (no prefix), or it uses a fallback
    /// while DPAPI CurrentUser works again.
    /// </summary>
    public static bool NeedsRewrite(string stored)
    {
        if (string.IsNullOrEmpty(stored))
            return false;
        if (!IsProtected(stored))
            return true;
        return !stored.StartsWith(UserPrefix, StringComparison.Ordinal) && CurrentUserWorks;
    }

    /// <summary>Whether DPAPI CurrentUser can encrypt and decrypt. Probed once per session.</summary>
    public static bool CurrentUserWorks
    {
        get
        {
            lock (Gate)
            {
                _currentUserWorks ??= ProbeCurrentUser(out _);
                return _currentUserWorks.Value;
            }
        }
    }

    /// <summary>
    /// Encrypts and decrypts a dummy value with DPAPI CurrentUser and logs the result with the Windows build,
    /// so support logs show a broken key store at startup instead of at the first save.
    /// </summary>
    public static void RunHealthProbe()
    {
        bool works;
        Exception error;
        lock (Gate)
        {
            works = ProbeCurrentUser(out error);
            _currentUserWorks = works;
        }

        string windows = $"Windows build {Environment.OSVersion.Version}";
        if (works)
            Log(LogKind.Info, $"Credential encryption check: Windows DPAPI works for this user ({windows}).");
        else
            Log(LogKind.Warning,
                $"Credential encryption check: Windows DPAPI refused to encrypt for this user ({windows}). " +
                "Songify will use a weaker fallback encryption for saved credentials.", error);
    }

    /// <summary>
    /// Encrypts <paramref name="plainText"/> for storage. Never throws and never returns plaintext.
    /// Returns an empty string when every method failed: the caller keeps the value in memory only.
    /// </summary>
    /// <param name="field">Name of the setting, for example "Spotify.RefreshToken". Bound to AES values so they cannot be swapped between fields.</param>
    public static string Protect(string plainText, string field)
    {
        if (string.IsNullOrEmpty(plainText))
            return "";

        try
        {
            byte[] data = Encoding.UTF8.GetBytes(plainText);

            if (ShouldTry(ref _currentUserWorks) && TryDpapiProtect(data, DataProtectionScope.CurrentUser, null, out string v))
            {
                Remember(ref _currentUserWorks, true);
                return UserPrefix + v;
            }
            Remember(ref _currentUserWorks, false);

            if (ShouldTry(ref _localMachineWorks) && TryDpapiProtect(data, DataProtectionScope.LocalMachine, MachineEntropy, out v))
            {
                Remember(ref _localMachineWorks, true);
                ReportFallback(SecretFallbackLevel.LocalMachine);
                return MachinePrefix + v;
            }
            Remember(ref _localMachineWorks, false);

            if (TryAesProtect(data, field, out v))
            {
                ReportFallback(SecretFallbackLevel.KeyFile);
                return AesPrefix + v;
            }
        }
        catch (Exception ex)
        {
            LogOnce("protect-unexpected", LogKind.Error, "Unexpected error while encrypting a secret.", ex);
        }

        ReportFallback(SecretFallbackLevel.Unavailable);
        return "";
    }

    /// <summary>
    /// Decrypts a stored value. Legacy plaintext is returned unchanged. Returns an empty string when the
    /// value cannot be decrypted here (other Windows user or PC, missing key file). Never throws.
    /// </summary>
    public static string Unprotect(string stored, string field)
    {
        if (string.IsNullOrEmpty(stored))
            return stored;

        try
        {
            if (stored.StartsWith(UserPrefix, StringComparison.Ordinal))
                return DpapiUnprotect(stored[UserPrefix.Length..], DataProtectionScope.CurrentUser, null);

            if (stored.StartsWith(MachinePrefix, StringComparison.Ordinal))
                return DpapiUnprotect(stored[MachinePrefix.Length..], DataProtectionScope.LocalMachine, MachineEntropy);

            if (stored.StartsWith(AesPrefix, StringComparison.Ordinal))
                return AesUnprotect(stored[AesPrefix.Length..], field);

            return UnprotectLegacy(stored);
        }
        catch (Exception ex)
        {
            LogOnce("unprotect-unexpected", LogKind.Error, "Unexpected error while decrypting a saved secret.", ex);
            return "";
        }
    }

    // ---------------- DPAPI ----------------

    private static bool ProbeCurrentUser(out Exception error)
    {
        error = null;
        try
        {
            byte[] probe = Encoding.UTF8.GetBytes("Songify DPAPI probe");
            byte[] encrypted = _dpapi.Protect(probe, null, DataProtectionScope.CurrentUser);
            byte[] decrypted = _dpapi.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            return decrypted.AsSpan().SequenceEqual(probe);
        }
        catch (Exception ex)
        {
            error = ex;
            return false;
        }
    }

    private static bool TryDpapiProtect(byte[] data, DataProtectionScope scope, byte[] entropy, out string value)
    {
        try
        {
            value = Convert.ToBase64String(_dpapi.Protect(data, entropy, scope));
            return true;
        }
        catch (Exception ex)
        {
            LogOnce("protect-" + scope, LogKind.Warning,
                $"Windows DPAPI ({scope}) refused to encrypt a secret. Trying the next method.", ex);
            value = null;
            return false;
        }
    }

    private static string DpapiUnprotect(string base64, DataProtectionScope scope, byte[] entropy)
    {
        try
        {
            byte[] decrypted = _dpapi.Unprotect(Convert.FromBase64String(base64), entropy, scope);
            return Encoding.UTF8.GetString(decrypted);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            LogOnce("unprotect-" + scope, LogKind.Warning, scope == DataProtectionScope.CurrentUser
                ? "Could not decrypt a saved secret (different Windows user or PC, or Windows' key storage is broken). The account has to be linked again."
                : "Could not decrypt a saved secret (different PC?). The account has to be linked again.");
            return "";
        }
    }

    /// <summary>Unprefixed values: DPAPI CurrentUser base64 from older versions, otherwise plaintext.</summary>
    private static string UnprotectLegacy(string stored)
    {
        byte[] blob;
        try
        {
            blob = Convert.FromBase64String(stored);
        }
        catch (FormatException)
        {
            return stored;
        }

        try
        {
            return Encoding.UTF8.GetString(_dpapi.Unprotect(blob, null, DataProtectionScope.CurrentUser));
        }
        catch (Exception)
        {
            // A real DPAPI blob that cannot be decrypted must not be mistaken for a plaintext secret.
            if (blob.AsSpan().StartsWith(DpapiBlobHeader))
            {
                LogOnce("unprotect-legacy", LogKind.Warning,
                    "Could not decrypt a saved secret from an older version (different Windows user or PC?). It has to be entered again.");
                return "";
            }

            return stored;
        }
    }

    // ---------------- AES-GCM with key file ----------------

    private static bool TryAesProtect(byte[] data, string field, out string value)
    {
        value = null;
        try
        {
            byte[] key = GetKey(create: true);
            if (key == null)
                return false;

            byte[] output = new byte[NonceSize + TagSize + data.Length];
            Span<byte> nonce = output.AsSpan(0, NonceSize);
            Span<byte> tag = output.AsSpan(NonceSize, TagSize);
            Span<byte> cipher = output.AsSpan(NonceSize + TagSize);
            RandomNumberGenerator.Fill(nonce);

            using AesGcm aes = new(key, TagSize);
            aes.Encrypt(nonce, data, cipher, tag, AssociatedData(field));
            value = Convert.ToBase64String(output);
            return true;
        }
        catch (Exception ex)
        {
            LogOnce("protect-aes", LogKind.Error, "Fallback encryption with the key file failed.", ex);
            return false;
        }
    }

    private static string AesUnprotect(string base64, string field)
    {
        byte[] key = GetKey(create: false);
        if (key == null)
        {
            LogOnce("unprotect-aes-key", LogKind.Warning,
                $"Could not decrypt a saved secret: the key file {_keyFilePath} is missing or unreadable. The account has to be linked again.");
            return "";
        }

        try
        {
            byte[] input = Convert.FromBase64String(base64);
            if (input.Length < NonceSize + TagSize)
                throw new CryptographicException("Value too short.");

            byte[] plain = new byte[input.Length - NonceSize - TagSize];
            using AesGcm aes = new(key, TagSize);
            aes.Decrypt(input.AsSpan(0, NonceSize), input.AsSpan(NonceSize + TagSize),
                input.AsSpan(NonceSize, TagSize), plain, AssociatedData(field));
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            LogOnce("unprotect-aes", LogKind.Warning,
                "Could not decrypt a saved secret with the key file (the key file was replaced?). The account has to be linked again.");
            return "";
        }
    }

    private static byte[] AssociatedData(string field) => Encoding.UTF8.GetBytes(field ?? "");

    private static byte[] GetKey(bool create)
    {
        lock (Gate)
        {
            if (_key != null)
                return _key;

            string path = _keyFilePath;
            try
            {
                if (File.Exists(path))
                    return _key = ReadKey(path);

                if (!create)
                    return null;

                byte[] key = RandomNumberGenerator.GetBytes(KeySize);
                WriteKeyAtomically(path, key);
                // Another Songify instance may have created the file first: use whatever is on disk.
                return _key = ReadKey(path);
            }
            catch (Exception ex)
            {
                LogOnce("key-file", LogKind.Error, $"Could not read or create the key file {path}.", ex);
                return null;
            }
        }
    }

    private static byte[] ReadKey(string path)
    {
        byte[] key = File.ReadAllBytes(path);
        if (key.Length != KeySize)
            throw new CryptographicException($"The key file has {key.Length} bytes instead of {KeySize}.");
        return key;
    }

    /// <summary>Writes a temp file readable only by the current user, then moves it into place.</summary>
    private static void WriteKeyAtomically(string path, byte[] key)
    {
        string directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, Path.GetRandomFileName());

        try
        {
            using (FileStream fs = CreateOwnerOnlyFile(temp))
            {
                fs.Write(key);
                fs.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(temp, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Lost the race against another instance; its key wins.
            }
        }
        finally
        {
            try { File.Delete(temp); } catch { /* already moved or gone */ }
        }
    }

    private static FileStream CreateOwnerOnlyFile(string path)
    {
        FileSecurity security = new();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
        {
            security.SetOwner(identity.User!);
            security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        }

        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None,
            4096, FileOptions.WriteThrough, security);
    }

    private static string DefaultKeyFilePath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Songify", "secret.key");

    // ---------------- State, reporting, logging ----------------

    private static bool ShouldTry(ref bool? works)
    {
        lock (Gate) return works != false;
    }

    private static void Remember(ref bool? works, bool value)
    {
        lock (Gate) works = value;
    }

    private static void ReportFallback(SecretFallbackLevel level)
    {
        lock (Gate)
        {
            if (level <= _fallback)
                return;
            _fallback = level;
        }

        string message = level switch
        {
            SecretFallbackLevel.LocalMachine =>
                "Saving credentials with Windows DPAPI for this PC (LocalMachine) because DPAPI for this user failed.",
            SecretFallbackLevel.KeyFile =>
                $"Saving credentials with AES-GCM and the key file {_keyFilePath} because Windows DPAPI failed.",
            _ => "Could not encrypt credentials with any method. They are kept in memory only and will not survive a restart."
        };
        Log(level == SecretFallbackLevel.Unavailable ? LogKind.Error : LogKind.Warning, message);

        try
        {
            FallbackUsed?.Invoke(level);
        }
        catch (Exception ex)
        {
            Log(LogKind.Error, "Showing the credential encryption warning failed.", ex);
        }
    }

    private enum LogKind { Info, Warning, Error }

    private static void LogOnce(string key, LogKind kind, string message, Exception ex = null)
    {
        lock (Gate)
        {
            if (!LoggedOnce.Add(key))
                return;
        }

        Log(kind, message, ex);
    }

    // Messages from before the config was loaded (ConfigHandler.ReadConfig decrypts secrets first).
    private static readonly List<(LogKind Kind, string Message, Exception Ex)> PendingLogs = [];

    private static void Log(LogKind kind, string message, Exception ex = null)
    {
        try
        {
            if (LogSink != null)
            {
                LogSink(message, ex);
                return;
            }

            // The logger touches app statics that read Settings: before the config is loaded, that would
            // initialize them with an empty config and crash the app later. Hold the message until then.
            if (Settings.CurrentConfig?.AppConfig == null)
            {
                lock (Gate) PendingLogs.Add((kind, message, ex));
                return;
            }

            FlushPendingLogs();
            WriteLog(kind, message, ex);
        }
        catch
        {
            // Logging must never turn a handled encryption failure into a crash.
        }
    }

    /// <summary>Writes messages that were held back because the config was not loaded yet.</summary>
    private static void FlushPendingLogs()
    {
        (LogKind Kind, string Message, Exception Ex)[] pending;
        lock (Gate)
        {
            if (PendingLogs.Count == 0)
                return;
            pending = [.. PendingLogs];
            PendingLogs.Clear();
        }

        foreach ((LogKind kind, string message, Exception ex) in pending)
            WriteLog(kind, message, ex);
    }

    private static void WriteLog(LogKind kind, string message, Exception ex)
    {
        switch (kind)
        {
            case LogKind.Info: Logger.Info(LogSource.Core, message); break;
            case LogKind.Warning: Logger.Warning(LogSource.Core, message, ex); break;
            default: Logger.Error(LogSource.Core, message, ex); break;
        }
    }
}
