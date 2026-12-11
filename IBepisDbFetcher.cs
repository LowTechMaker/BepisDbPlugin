namespace SceneGallery.Plugin.BepisDb;

/// <summary>
/// What one card request ended in. <see cref="ChallengeRequired"/> is its own
/// state: Cloudflare asking for a browser check is neither "the card is not
/// there" nor a transient failure, and only the user can resolve it.
/// </summary>
internal enum BepisDbFetchStatus
{
    Found,
    NotFound,
    ChallengeRequired,
    Failed,
}

internal readonly record struct BepisDbFetchResult(BepisDbFetchStatus Status, BepisDbCardData? Card = null)
{
    internal static BepisDbFetchResult Found(BepisDbCardData card) => new(BepisDbFetchStatus.Found, card);
    internal static readonly BepisDbFetchResult NotFound = new(BepisDbFetchStatus.NotFound);
    internal static readonly BepisDbFetchResult ChallengeRequired = new(BepisDbFetchStatus.ChallengeRequired);
    internal static readonly BepisDbFetchResult Failed = new(BepisDbFetchStatus.Failed);
}

internal interface IBepisDbFetcher : IDisposable
{
    Task<BepisDbFetchResult> FetchCardAsync(string cardType, string numericId, CancellationToken ct);
}
