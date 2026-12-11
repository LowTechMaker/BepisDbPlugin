using System.Text.Json;
using System.Text.Json.Serialization;

namespace SceneGallery.Plugin.BepisDb;

/// <summary>
/// The Cloudflare session BepisDB needs: the <c>cf_clearance</c> cookie and the
/// user agent it was issued to. The user-facing settings belong to the host;
/// this is plugin-owned data. It is stored in <c>session.json</c>, with the
/// cookie protected by CurrentUser DPAPI and never logged. SDK 1.x kept the same
/// two values in <c>settings.json</c>; that file is read when <c>session.json</c>
/// does not exist yet, and never written, so rolling back to 1.x still works.
/// </summary>
internal sealed class SessionCookies
{
    internal const string FileName = "session.json";
    internal const string LegacyFileName = "settings.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string? CfClearanceCookie { get; set; }
    public string? UserAgent { get; set; }

    internal SessionCookies Clone() => new() { CfClearanceCookie = CfClearanceCookie, UserAgent = UserAgent };

    public static SessionCookies Load(string storageDirectory, Action<string> log)
    {
        foreach (var name in new[] { FileName, LegacyFileName })
        {
            var path = Path.Combine(storageDirectory, name);
            try
            {
                if (!File.Exists(path)) continue;
                var document = JsonSerializer.Deserialize<SessionDocument>(File.ReadAllText(path), JsonOptions) ?? new();
                return new SessionCookies
                {
                    CfClearanceCookie = DpapiSecretProtector.Unprotect(
                        document.CfClearanceCookie,
                        "cfClearanceCookie",
                        log,
                        out _),
                    UserAgent = document.UserAgent,
                };
            }
            catch (Exception ex)
            {
                log($"{name} unreadable, trying the next source: {ex.Message}");
            }
        }

        return new SessionCookies();
    }

    public void Save(string storageDirectory, Action<string> log)
    {
        var path = Path.Combine(storageDirectory, FileName);
        try
        {
            var tempPath = path + ".tmp";
            var document = new SessionDocument
            {
                CfClearanceCookie = DpapiSecretProtector.Protect(CfClearanceCookie),
                UserAgent = UserAgent,
            };
            File.WriteAllText(tempPath, JsonSerializer.Serialize(document, JsonOptions));
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            log($"session save failed: {ex.Message}");
        }
    }

    private sealed class SessionDocument
    {
        public string? CfClearanceCookie { get; set; }
        public string? UserAgent { get; set; }
    }
}
