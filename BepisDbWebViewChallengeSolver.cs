using SceneGallery.PluginCore.WebView;
using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.BepisDb;

/// <summary>
/// Lets the user pass BepisDB's Cloudflare check in a WebView2 window on the
/// plugin's own browser profile (slot <c>account</c>, never shared). The
/// window appears while an import runs; once the check is passed the cookie
/// and user agent are read out and the window is closed.
/// </summary>
internal sealed class BepisDbWebViewChallengeSolver(IBrowserProfiles profiles, Action<string> log) : IBepisDbChallengeSolver
{
    internal const string SiteUrl = "https://db.bepis.moe/";
    internal const string ProfileSlot = "account";
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    public async Task<BepisDbChallengeCookies?> SolveAsync(CancellationToken ct)
    {
        if (!WebViewPage.IsAvailable())
        {
            log("BepisDB: the WebView2 runtime is not installed, so the Cloudflare check cannot be shown.");
            return null;
        }

        await using var lease = await profiles.AcquireAsync(ProfileSlot, ct).ConfigureAwait(false);
        var page = new WebViewPage(lease.UserDataFolder, "BepisDB", "BepisDB - Complete the Cloudflare check", log);
        var shown = false;
        try
        {
            page.BeginOperation();
            try
            {
                await page.EnsureInitializedAsync().ConfigureAwait(false);
                await page.ShowChallengeWindowAsync(SiteUrl).ConfigureAwait(false);
                shown = true;
                return await WaitForClearanceAsync(page, ct).ConfigureAwait(false);
            }
            finally
            {
                if (shown)
                {
                    try { await page.HideChallengeWindowAsync().ConfigureAwait(false); }
                    catch (Exception ex) { log($"BepisDB: could not hide the check window: {ex.Message}"); }
                }
                page.EndOperation();
            }
        }
        finally
        {
            // Dispose drains on the caller's thread for up to its deadline; keep that off ours.
            await Task.Run(page.Dispose).ConfigureAwait(false);
        }
    }

    /// <summary>The page title once the real BepisDB site (not the check interstitial) has loaded.</summary>
    internal static bool IsCompletionTitle(string? title)
        => title is not null
            && title.Contains("BepisDB", StringComparison.OrdinalIgnoreCase)
            && !title.Contains("challenge", StringComparison.OrdinalIgnoreCase)
            && !title.Contains("just a moment", StringComparison.OrdinalIgnoreCase);

    private async Task<BepisDbChallengeCookies?> WaitForClearanceAsync(IWebViewPage page, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CheckTimeout);
        try
        {
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var cookies = await TryReadClearanceAsync(page).ConfigureAwait(false);
                if (cookies is not null)
                    return cookies;
                await Task.Delay(PollInterval, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log("BepisDB: the Cloudflare check was not completed in time.");
            return null;
        }
    }

    private async Task<BepisDbChallengeCookies?> TryReadClearanceAsync(IWebViewPage page)
    {
        try
        {
            return await page.RunOnWebViewThread<BepisDbChallengeCookies?>(async webView =>
            {
                var title = WebViewPage.UnwrapScriptResult(await webView.ExecuteScriptAsync("document.title"));
                if (!IsCompletionTitle(title))
                    return null;

                var cookies = await webView.CookieManager.GetCookiesAsync(SiteUrl);
                var clearance = cookies.FirstOrDefault(cookie => cookie.Name == "cf_clearance")?.Value;
                if (string.IsNullOrEmpty(clearance))
                    return null;

                var userAgent = WebViewPage.UnwrapScriptResult(await webView.ExecuteScriptAsync("navigator.userAgent"));
                return new BepisDbChallengeCookies(clearance, userAgent);
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Navigation in flight can make a script call fail; the next poll tries again.
            return null;
        }
    }
}
