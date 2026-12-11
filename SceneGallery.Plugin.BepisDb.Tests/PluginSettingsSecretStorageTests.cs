using System.Text.Json;

namespace SceneGallery.Plugin.BepisDb.Tests;

/// <summary>The Cloudflare cookie is the only secret the plugin owns; these cover how it is stored and migrated.</summary>
public sealed class PluginSettingsSecretStorageTests
{
    private const string TestSecret = "test-cf-clearance-value";

    [Fact]
    public void LegacySettingsFile_LoadsWithoutRewriteAndSaveWritesAnEncryptedSessionFile()
    {
        using var directory = new SecretStorageTempDirectory();
        var legacyPath = Path.Combine(directory.Path, SessionCookies.LegacyFileName);
        var sessionPath = Path.Combine(directory.Path, SessionCookies.FileName);
        var legacyJson = $$"""
            {
              "cfClearanceCookie": "{{TestSecret}}",
              "userAgent": "test-agent",
              "destinationFolderName": "TestBepis"
            }
            """;
        File.WriteAllText(legacyPath, legacyJson);

        var session = SessionCookies.Load(directory.Path, _ => { });

        Assert.Equal(TestSecret, session.CfClearanceCookie);
        Assert.Equal("test-agent", session.UserAgent);
        Assert.False(File.Exists(sessionPath));

        session.Save(directory.Path, _ => { });

        var persistedValue = ReadSecret(sessionPath);
        Assert.StartsWith(DpapiSecretProtector.Prefix, persistedValue);
        Assert.DoesNotContain(TestSecret, File.ReadAllText(sessionPath));
        Assert.Equal(TestSecret, SessionCookies.Load(directory.Path, _ => { }).CfClearanceCookie);
        // The 1.x file stays as it was, so rolling back to the old plugin still works.
        Assert.Equal(legacyJson, File.ReadAllText(legacyPath));
    }

    [Fact]
    public void SessionFile_TakesPrecedenceOverTheLegacyFile()
    {
        using var directory = new SecretStorageTempDirectory();
        File.WriteAllText(Path.Combine(directory.Path, SessionCookies.LegacyFileName),
            """{"cfClearanceCookie":"old-cookie","userAgent":"old-agent"}""");
        new SessionCookies { CfClearanceCookie = "new-cookie", UserAgent = "new-agent" }.Save(directory.Path, _ => { });

        var loaded = SessionCookies.Load(directory.Path, _ => { });

        Assert.Equal("new-cookie", loaded.CfClearanceCookie);
        Assert.Equal("new-agent", loaded.UserAgent);
    }

    [Fact]
    public void TamperedCiphertext_LoadsAsUnsetAndLogsSafeWarning()
    {
        using var directory = new SecretStorageTempDirectory();
        var path = Path.Combine(directory.Path, SessionCookies.FileName);
        var encryptedValue = DpapiSecretProtector.Protect(TestSecret)!;
        var bytes = Convert.FromBase64String(encryptedValue[DpapiSecretProtector.Prefix.Length..]);
        bytes[^1] ^= 0xff;
        var tamperedValue = DpapiSecretProtector.Prefix + Convert.ToBase64String(bytes);
        File.WriteAllText(path, $$"""{"cfClearanceCookie":"{{tamperedValue}}"}""");
        var logs = new List<string>();

        var session = SessionCookies.Load(directory.Path, logs.Add);

        Assert.Null(session.CfClearanceCookie);
        var warning = Assert.Single(logs);
        Assert.Equal(
            "WARNING: Secret setting 'cfClearanceCookie' could not be decrypted (DPAPI decryption failed). It may belong to a different computer or Windows user; configure it again.",
            warning);
        Assert.DoesNotContain(TestSecret, warning);
        Assert.DoesNotContain(tamperedValue, warning);
    }

    [Fact]
    public void NullAndEmpty_AreNotTaggedAsProtectedValues()
    {
        using var directory = new SecretStorageTempDirectory();
        var path = Path.Combine(directory.Path, SessionCookies.FileName);

        new SessionCookies { CfClearanceCookie = null }.Save(directory.Path, _ => { });
        using (var nullDocument = JsonDocument.Parse(File.ReadAllText(path)))
            Assert.False(nullDocument.RootElement.TryGetProperty("cfClearanceCookie", out _));

        new SessionCookies { CfClearanceCookie = "" }.Save(directory.Path, _ => { });
        Assert.Equal("", ReadSecret(path));
    }

    [Fact]
    public void UnreadableSessionFile_FallsBackToTheLegacyFile()
    {
        using var directory = new SecretStorageTempDirectory();
        File.WriteAllText(Path.Combine(directory.Path, SessionCookies.FileName), "{ not json");
        File.WriteAllText(Path.Combine(directory.Path, SessionCookies.LegacyFileName),
            """{"cfClearanceCookie":"legacy-cookie"}""");
        var logs = new List<string>();

        var session = SessionCookies.Load(directory.Path, logs.Add);

        Assert.Equal("legacy-cookie", session.CfClearanceCookie);
        Assert.Contains(logs, message => message.Contains(SessionCookies.FileName, StringComparison.Ordinal));
    }

    private static string ReadSecret(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("cfClearanceCookie").GetString()!;
    }

    private sealed class SecretStorageTempDirectory : IDisposable
    {
        public SecretStorageTempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "SceneGallery.Plugin.BepisDb.Tests",
                "SecretStorage",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // Best-effort cleanup for a test-only temporary directory.
            }
        }
    }
}
