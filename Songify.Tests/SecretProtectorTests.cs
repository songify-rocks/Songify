using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Songify_Slim.Util.Configuration;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Songify.Tests;

/// <summary>Real Windows DPAPI, with switches to make each scope fail like a broken key store.</summary>
internal sealed class FakeDpapi : IDpapi
{
    private readonly WindowsDpapi _real = new();

    public HashSet<DataProtectionScope> FailProtect { get; } = [];
    public HashSet<DataProtectionScope> FailUnprotect { get; } = [];
    public Func<Exception> Failure { get; set; } = () => new CryptographicException("Key not valid for use in specified state.");
    public int CurrentUserProtectCalls { get; private set; }

    public byte[] Protect(byte[] data, byte[] entropy, DataProtectionScope scope)
    {
        if (scope == DataProtectionScope.CurrentUser)
            CurrentUserProtectCalls++;
        if (FailProtect.Contains(scope))
            throw Failure();
        return _real.Protect(data, entropy, scope);
    }

    public byte[] Unprotect(byte[] data, byte[] entropy, DataProtectionScope scope)
    {
        if (FailUnprotect.Contains(scope))
            throw Failure();
        return _real.Unprotect(data, entropy, scope);
    }

    public void BreakCurrentUser()
    {
        FailProtect.Add(DataProtectionScope.CurrentUser);
        FailUnprotect.Add(DataProtectionScope.CurrentUser);
    }

    public void BreakAll()
    {
        BreakCurrentUser();
        FailProtect.Add(DataProtectionScope.LocalMachine);
        FailUnprotect.Add(DataProtectionScope.LocalMachine);
    }
}

public sealed class SecretProtectorTests : IDisposable
{
    private const string Field = "Spotify.RefreshToken";
    private const string Secret = "AQBx-refresh-token_ÄÖÜ-🎵";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SongifyTests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeDpapi _dpapi = new();
    private readonly List<string> _log = [];
    private readonly List<SecretFallbackLevel> _fallbacks = [];

    public SecretProtectorTests()
    {
        Directory.CreateDirectory(_dir);
        SecretProtector.LogSink = (message, _) => _log.Add(message);
        SecretProtector.Dpapi = _dpapi;
        SecretProtector.KeyFilePath = Path.Combine(_dir, "Songify", "secret.key");
        SecretProtector.ResetState();
        SecretProtector.FallbackUsed += OnFallback;
    }

    public void Dispose()
    {
        SecretProtector.FallbackUsed -= OnFallback;
        SecretProtector.Dpapi = null;
        SecretProtector.KeyFilePath = null;
        SecretProtector.LogSink = null;
        SecretProtector.ResetState();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private void OnFallback(SecretFallbackLevel level) => _fallbacks.Add(level);

    /// <summary>Starts a new "session" with the same key file, as after an app restart.</summary>
    private void Restart() => SecretProtector.ResetState();

    // ---------------- Round trips for each method ----------------

    [Fact]
    public void CurrentUser_RoundTrips_WithDpapiPrefix()
    {
        string stored = SecretProtector.Protect(Secret, Field);

        Assert.StartsWith("dpapi:", stored);
        Assert.Equal(Secret, SecretProtector.Unprotect(stored, Field));
        Assert.Empty(_fallbacks);
        Assert.Equal(SecretFallbackLevel.None, SecretProtector.CurrentFallback);
    }

    [Fact]
    public void LocalMachine_IsUsed_WhenCurrentUserFails()
    {
        _dpapi.BreakCurrentUser();

        string stored = SecretProtector.Protect(Secret, Field);

        Assert.StartsWith("dpapim:", stored);
        Assert.Equal(Secret, SecretProtector.Unprotect(stored, Field));
        Assert.Equal([SecretFallbackLevel.LocalMachine], _fallbacks);
    }

    [Fact]
    public void LocalMachine_UsesAppEntropy()
    {
        _dpapi.BreakCurrentUser();
        string stored = SecretProtector.Protect(Secret, Field);

        byte[] blob = Convert.FromBase64String(stored["dpapim:".Length..]);
        Assert.ThrowsAny<CryptographicException>(() =>
            ProtectedData.Unprotect(blob, null, DataProtectionScope.LocalMachine));
    }

    [Fact]
    public void Aes_IsUsed_WhenDpapiFailsCompletely()
    {
        _dpapi.BreakAll();

        string stored = SecretProtector.Protect(Secret, Field);

        Assert.StartsWith("aes1:", stored);
        Assert.Equal(Secret, SecretProtector.Unprotect(stored, Field));
        Assert.Equal([SecretFallbackLevel.KeyFile], _fallbacks);
        Assert.Equal(32, new FileInfo(SecretProtector.KeyFilePath).Length);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(SecretProtector.KeyFilePath)!, "*", SearchOption.TopDirectoryOnly)
            .Where(f => f != SecretProtector.KeyFilePath));
    }

    [Fact]
    public void Aes_Format_IsNonceTagCiphertext()
    {
        _dpapi.BreakAll();

        string stored = SecretProtector.Protect(Secret, Field);
        byte[] raw = Convert.FromBase64String(stored["aes1:".Length..]);

        Assert.Equal(12 + 16 + Encoding.UTF8.GetByteCount(Secret), raw.Length);
    }

    [Fact]
    public void Aes_SurvivesRestart_WithSameKeyFile()
    {
        _dpapi.BreakAll();
        string stored = SecretProtector.Protect(Secret, Field);

        Restart();

        Assert.Equal(Secret, SecretProtector.Unprotect(stored, Field));
    }

    [Fact]
    public void Aes_ValueCannotBeMovedToAnotherField()
    {
        _dpapi.BreakAll();
        string stored = SecretProtector.Protect(Secret, Field);

        Assert.Equal("", SecretProtector.Unprotect(stored, "Spotify.ClientSecret"));
    }

    [Fact]
    public void Aes_MissingKeyFile_ReturnsEmpty_AndLogsOnce()
    {
        _dpapi.BreakAll();
        string stored = SecretProtector.Protect(Secret, Field);
        Restart();
        File.Delete(SecretProtector.KeyFilePath);
        _log.Clear();

        Assert.Equal("", SecretProtector.Unprotect(stored, Field));
        Assert.Equal("", SecretProtector.Unprotect(stored, Field));
        Assert.Single(_log);
        Assert.False(File.Exists(SecretProtector.KeyFilePath), "Decrypting must not create a new key.");
    }

    [Fact]
    public void Aes_UnreadableKeyFile_ReturnsEmpty()
    {
        _dpapi.BreakAll();
        string stored = SecretProtector.Protect(Secret, Field);
        Restart();
        File.WriteAllBytes(SecretProtector.KeyFilePath, [1, 2, 3]);

        Assert.Equal("", SecretProtector.Unprotect(stored, Field));
    }

    // ---------------- Protect never throws ----------------

    [Fact]
    public void Protect_ReturnsEmpty_WhenEverythingFails()
    {
        _dpapi.BreakAll();
        // A directory where the key file should be: it can neither be read nor created.
        Directory.CreateDirectory(SecretProtector.KeyFilePath);

        string stored = SecretProtector.Protect(Secret, Field);

        Assert.Equal("", stored);
        Assert.Equal(SecretFallbackLevel.Unavailable, SecretProtector.CurrentFallback);
        Assert.Contains(SecretFallbackLevel.Unavailable, _fallbacks);
    }

    [Theory]
    [InlineData(typeof(CryptographicException))]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(PlatformNotSupportedException))]
    public void Protect_AndUnprotect_NeverThrow(Type exceptionType)
    {
        _dpapi.Failure = () => (Exception)Activator.CreateInstance(exceptionType, "simulated")!;
        _dpapi.BreakAll();
        Directory.CreateDirectory(SecretProtector.KeyFilePath);

        string stored = SecretProtector.Protect(Secret, Field);
        string legacy = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(Secret), null, DataProtectionScope.CurrentUser));

        Assert.Equal("", stored);
        Assert.Equal("", SecretProtector.Unprotect("dpapi:" + legacy, Field));
        Assert.Equal("", SecretProtector.Unprotect("dpapim:" + legacy, Field));
        Assert.Equal("", SecretProtector.Unprotect("aes1:" + legacy, Field));
        Assert.Equal("", SecretProtector.Unprotect(legacy, Field));
        Assert.Equal("", SecretProtector.Unprotect("dpapi:not base64!", Field));
    }

    [Fact]
    public void FallbackEvent_IsRaisedOncePerLevel()
    {
        _dpapi.BreakCurrentUser();

        for (int i = 0; i < 5; i++)
            SecretProtector.Protect(Secret + i, Field);

        Assert.Equal([SecretFallbackLevel.LocalMachine], _fallbacks);
    }

    [Fact]
    public void CurrentUser_IsNotRetried_AfterItFailedInThisSession()
    {
        _dpapi.BreakCurrentUser();

        for (int i = 0; i < 5; i++)
            SecretProtector.Protect(Secret + i, Field);

        Assert.Equal(1, _dpapi.CurrentUserProtectCalls);
        Assert.Single(_log, m => m.Contains("CurrentUser", StringComparison.Ordinal));
    }

    [Fact]
    public void HealthProbe_SkipsCurrentUser_WhenBroken()
    {
        _dpapi.BreakCurrentUser();

        SecretProtector.RunHealthProbe();
        Assert.False(SecretProtector.CurrentUserWorks);
        Assert.Contains(_log, m => m.Contains("Windows build", StringComparison.Ordinal));

        Assert.StartsWith("dpapim:", SecretProtector.Protect(Secret, Field));
        Assert.Equal(1, _dpapi.CurrentUserProtectCalls); // the probe only
    }

    [Fact]
    public void EmptyValues_StayEmpty()
    {
        Assert.Equal("", SecretProtector.Protect("", Field));
        Assert.Equal("", SecretProtector.Protect(null, Field));
        Assert.Equal("", SecretProtector.Unprotect("", Field));
        Assert.Null(SecretProtector.Unprotect(null, Field));
        Assert.False(SecretProtector.NeedsRewrite(""));
    }

    // ---------------- Legacy formats ----------------

    [Fact]
    public void Legacy_UnprefixedDpapi_SongifyApiKey_IsDecrypted()
    {
        // Format written by the old Settings.EncryptString.
        string legacy = Convert.ToBase64String(
            ProtectedData.Protect(Encoding.UTF8.GetBytes("songify-api-key"), null, DataProtectionScope.CurrentUser));

        Assert.Equal("songify-api-key", SecretProtector.Unprotect(legacy, Settings.SongifyApiKeyField));
        Assert.True(SecretProtector.NeedsRewrite(legacy));
    }

    [Theory]
    [InlineData("BQDx9plain-access-token")]
    [InlineData("AQAB")] // valid base64, but not a DPAPI blob
    [InlineData("my proxy password")]
    public void Legacy_Plaintext_IsReturnedUnchanged(string plain)
    {
        Assert.Equal(plain, SecretProtector.Unprotect(plain, Field));
        Assert.True(SecretProtector.NeedsRewrite(plain));
    }

    [Fact]
    public void Legacy_DpapiBlobThatCannotBeDecrypted_IsNotTreatedAsPlaintext()
    {
        string legacy = Convert.ToBase64String(
            ProtectedData.Protect(Encoding.UTF8.GetBytes("songify-api-key"), null, DataProtectionScope.CurrentUser));
        _dpapi.BreakCurrentUser();

        Assert.Equal("", SecretProtector.Unprotect(legacy, Settings.SongifyApiKeyField));
    }

    [Fact]
    public void Legacy_PlaintextSpotifyCredentials_Load()
    {
        SpotifyCredentials stored = new()
        {
            AccessToken = "access",
            RefreshToken = "refresh",
            ClientSecret = "",
            ProxyPassword = "proxy"
        };

        SpotifyCredentials loaded = stored.FromStored();

        Assert.Equal("access", loaded.AccessToken);
        Assert.Equal("refresh", loaded.RefreshToken);
        Assert.Equal("proxy", loaded.ProxyPassword);
        Assert.True(stored.NeedsSecretRewrite);
    }

    // ---------------- Upgrade once DPAPI CurrentUser works again ----------------

    [Theory]
    [InlineData(false)] // dpapim:
    [InlineData(true)]  // aes1:
    public void Upgrade_FallbackValue_IsRewrittenAsDpapi_WhenCurrentUserWorksAgain(bool breakLocalMachine)
    {
        if (breakLocalMachine)
            _dpapi.BreakAll();
        else
            _dpapi.BreakCurrentUser();

        string fallback = SecretProtector.Protect(Secret, Field);
        Assert.StartsWith(breakLocalMachine ? "aes1:" : "dpapim:", fallback);
        Assert.False(SecretProtector.NeedsRewrite(fallback), "No rewrite while CurrentUser is still broken.");

        // Windows' key storage is repaired; Songify restarts.
        _dpapi.FailProtect.Clear();
        _dpapi.FailUnprotect.Clear();
        Restart();
        SecretProtector.RunHealthProbe();

        Assert.True(SecretProtector.NeedsRewrite(fallback));
        string upgraded = SecretProtector.Protect(SecretProtector.Unprotect(fallback, Field), Field);
        Assert.StartsWith("dpapi:", upgraded);
        Assert.Equal(Secret, SecretProtector.Unprotect(upgraded, Field));
        Assert.False(SecretProtector.NeedsRewrite(upgraded));
    }

    [Fact]
    public void Upgrade_SpotifyCredentials_FromFallbackToDpapi()
    {
        _dpapi.BreakAll();
        SpotifyCredentials live = new() { AccessToken = "a", RefreshToken = "r", ClientSecret = "c", ProxyPassword = "" };
        SpotifyCredentials onDisk = live.ToStored();
        Assert.StartsWith("aes1:", onDisk.RefreshToken);
        Assert.False(onDisk.NeedsSecretRewrite);

        _dpapi.FailProtect.Clear();
        _dpapi.FailUnprotect.Clear();
        Restart();

        Assert.True(onDisk.NeedsSecretRewrite);
        SpotifyCredentials loaded = onDisk.FromStored();
        Assert.True(SpotifyCredentials.AllSecretsDecrypted(onDisk, loaded));
        SpotifyCredentials rewritten = loaded.ToStored();
        Assert.StartsWith("dpapi:", rewritten.AccessToken);
        Assert.StartsWith("dpapi:", rewritten.RefreshToken);
        Assert.StartsWith("dpapi:", rewritten.ClientSecret);
        Assert.False(rewritten.NeedsSecretRewrite);
        Assert.Equal("r", rewritten.FromStored().RefreshToken);
    }

    [Fact]
    public void ToStored_KeepsInMemoryValues_WhenEncryptionFails()
    {
        _dpapi.BreakAll();
        Directory.CreateDirectory(SecretProtector.KeyFilePath);
        SpotifyCredentials live = new() { AccessToken = "a", RefreshToken = "r" };

        SpotifyCredentials onDisk = live.ToStored();

        Assert.Equal("", onDisk.RefreshToken);
        Assert.Equal("r", live.RefreshToken);
        Assert.False(SpotifyCredentials.AllSecretsDecrypted(live, onDisk));
    }
}
