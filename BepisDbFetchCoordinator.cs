using System.Collections.Concurrent;
using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.BepisDb;

/// <summary>
/// Owns provider cache policy and shared fetches; never owns an SDK context or HTTP transport.
/// When the transport reports a Cloudflare challenge, the fetch asks <paramref name="solveChallenge"/>
/// (given the generation that was challenged) and retries once on the new generation.
/// </summary>
internal sealed class BepisDbFetchCoordinator(
    BepisDbSessionOwner sessions,
    ArtworkDiskCache cache,
    Action<string> log,
    Func<Func<Task<ArtworkFetchResult>>, Task<ArtworkFetchResult>> runProducer,
    Func<long, CancellationToken, Task<bool>> solveChallenge,
    CancellationToken shutdownToken)
{
    private readonly ConcurrentDictionary<FetchKey, Lazy<Task<ArtworkFetchResult>>> _inFlight = new();
    private readonly ConcurrentDictionary<string, ArtworkDiskCache.CachedArtwork> _unsaved = new();

    internal AuthorInfo? GetAuthorInfo(AuthorKey key)
    {
        if (key.ProviderId != BepisDbFilenameParser.ProviderId) return null;
        var entry = cache.FindByUploaderId(key.Id);
        return entry?.UploaderName is null ? null
            : new AuthorInfo(key, entry.UploaderName, null, BepisDbCardMapper.GetProfileUrl(key), entry.FetchedAt);
    }

    // The runtime admits this synchronous cache/read/start step before calling it.
    // Only the winning lazy starts a tracked producer; caller tokens never enter that producer.
    internal Task<ArtworkFetchResult> FetchArtworkAsync(ArtworkId id, bool saveToLocalCache)
    {
        if (id.ProviderId != BepisDbFilenameParser.ProviderId) return Task.FromResult(ArtworkFetchResult.Failed);
        if (cache.TryGet(id.Id, out var cached) && cached.Title is not null)
            return Task.FromResult(ToResult(BepisDbCardMapper.ToArtworkInfo(id, cached, true)));
        if (saveToLocalCache && _unsaved.TryRemove(id.Id, out var unsaved))
        {
            cache.Set(id.Id, unsaved);
            return Task.FromResult(ToResult(BepisDbCardMapper.ToArtworkInfo(id, unsaved, true)));
        }

        var lease = sessions.Acquire();
        var key = new FetchKey(id.Id, saveToLocalCache, lease.GenerationId);
        Lazy<Task<ArtworkFetchResult>> candidate = null!;
        candidate = new Lazy<Task<ArtworkFetchResult>>(() => RunLeasedFetchAsync(id, key, lease, candidate));
        var selected = _inFlight.GetOrAdd(key, candidate);
        if (!ReferenceEquals(candidate, selected)) lease.Dispose();
        return selected.Value;
    }

    private static ArtworkFetchResult ToResult(ArtworkInfo? info)
        => info is null ? ArtworkFetchResult.Failed : ArtworkFetchResult.Found(info);

    private async Task<ArtworkFetchResult> RunLeasedFetchAsync(ArtworkId id, FetchKey key,
        BepisDbSessionOwner.Lease lease, Lazy<Task<ArtworkFetchResult>> identity)
    {
        try
        {
            return await runProducer(() => FetchAsync(id, key.Save, lease)).ConfigureAwait(false);
        }
        finally
        {
            lease.Dispose();
            _inFlight.TryRemove(new KeyValuePair<FetchKey, Lazy<Task<ArtworkFetchResult>>>(key, identity));
        }
    }

    private async Task<ArtworkFetchResult> FetchAsync(ArtworkId id, bool save, BepisDbSessionOwner.Lease lease)
    {
        BepisDbSessionOwner.Lease? retryLease = null;
        try
        {
            var parsed = BepisDbCategoryHelper.ParseCompositeId(id.Id);
            if (parsed is null)
            {
                log($"Cannot parse composite ID: {id.Id}");
                return ArtworkFetchResult.Failed;
            }

            var cardType = parsed.Value.Category.ToCardType();
            var activeLease = lease;
            var result = await lease.Fetcher.FetchCardAsync(cardType, parsed.Value.NumericId, shutdownToken)
                .ConfigureAwait(false);
            if (result.Status == BepisDbFetchStatus.ChallengeRequired)
            {
                if (!await solveChallenge(lease.GenerationId, shutdownToken).ConfigureAwait(false))
                {
                    log($"BepisDB check was not completed; {id.Id} was not fetched.");
                    return ArtworkFetchResult.Failed;
                }
                // The check replaced the session: ask again through the new generation.
                retryLease = sessions.Acquire();
                activeLease = retryLease;
                result = await retryLease.Fetcher.FetchCardAsync(cardType, parsed.Value.NumericId, shutdownToken)
                    .ConfigureAwait(false);
            }

            switch (result.Status)
            {
                case BepisDbFetchStatus.Found:
                    var entry = BepisDbCardMapper.ToCacheEntry(result.Card!);
                    var published = sessions.TryPublish(activeLease, () =>
                    {
                        if (save)
                        {
                            cache.Set(id.Id, entry);
                            _unsaved.TryRemove(id.Id, out _);
                        }
                        else
                            _unsaved[id.Id] = entry;
                    });
                    return ToResult(BepisDbCardMapper.ToArtworkInfo(id, entry, save && published));
                case BepisDbFetchStatus.NotFound:
                    return ArtworkFetchResult.Gone;
                case BepisDbFetchStatus.ChallengeRequired:
                    log($"BepisDB still asks for a check after it was completed; {id.Id} was not fetched.");
                    return ArtworkFetchResult.Failed;
                default:
                    return ArtworkFetchResult.Failed;
            }
        }
        catch (OperationCanceledException) { return ArtworkFetchResult.Failed; }
        catch (Exception ex)
        {
            log($"fetch failed for BepisDB artwork {id.Id}: {ex.Message}");
            return ArtworkFetchResult.Failed;
        }
        finally
        {
            retryLease?.Dispose();
        }
    }

    private readonly record struct FetchKey(string Id, bool Save, long Generation);
}
