namespace SceneGallery.Plugin.BepisDb;

/// <summary>What a completed Cloudflare check hands back: the clearance cookie and the user agent it was issued to.</summary>
internal sealed record BepisDbChallengeCookies(string CfClearance, string UserAgent);

/// <summary>
/// Lets the user pass BepisDB's Cloudflare check in a browser window.
/// Returns null when the check was not completed (timed out, no WebView2).
/// Cancellation (host shutdown) surfaces as <see cref="OperationCanceledException"/>.
/// </summary>
internal interface IBepisDbChallengeSolver
{
    Task<BepisDbChallengeCookies?> SolveAsync(CancellationToken ct);
}
