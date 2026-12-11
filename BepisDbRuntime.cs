using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.BepisDb;

/// <summary>Composition root and sole lifetime owner. Dependencies never refer back to this type.</summary>
internal sealed class BepisDbRuntime : IDisposable
{
    internal const string DestinationFolderKey = "destinationFolderName";
    internal const string DefaultDestinationFolder = "BepisDB";

    /// <summary>After a check the user did not complete, later fetches fail at once instead of reopening the window.</summary>
    internal static readonly TimeSpan ChallengeCooldown = TimeSpan.FromSeconds(60);

    private readonly object _sessionGate = new();
    private readonly object _challengeGate = new();
    private readonly string _storageDirectory;
    private readonly Action<string> _log;
    private readonly SessionCookies _session;
    private readonly IBepisDbChallengeSolver _solver;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ArtworkDiskCache _cache;
    private readonly BepisDbSessionOwner _sessions;
    private readonly BepisDbFetchCoordinator _coordinator;
    private readonly PluginOperationDrain _drain;
    private Task<bool>? _challenge;
    private DateTimeOffset? _lastChallengeFailure;

    internal BepisDbRuntime(string storageDirectory, Action<string> log, IBepisDbChallengeSolver solver,
        Func<SessionCookies, IBepisDbFetcher>? fetcherFactory = null, TimeSpan? disposeTimeout = null,
        TimeProvider? timeProvider = null)
    {
        _storageDirectory = storageDirectory;
        _log = log;
        _solver = solver;
        _time = timeProvider ?? TimeProvider.System;
        _session = SessionCookies.Load(_storageDirectory, _log);
        _cache = new ArtworkDiskCache(_storageDirectory, _log);
        var rateLimiter = new RateLimiter(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5));
        try
        {
            _sessions = new BepisDbSessionOwner(_session,
                fetcherFactory ?? (session => new CookieHttpFetcher(session, rateLimiter, _log)));
        }
        catch
        {
            try { _cache.Dispose(); } finally { _shutdown.Dispose(); }
            throw;
        }
        _drain = new PluginOperationDrain(nameof(BepisDbPlugin), disposeTimeout ?? TimeSpan.FromSeconds(10),
            _shutdown.Cancel,
            _ => { _sessions.Dispose(); return Task.CompletedTask; },
            () => { try { _cache.Dispose(); } finally { _shutdown.Dispose(); } },
            count => _log($"BepisDB shutdown timed out with {count} active producer(s); deferring cache disposal."),
            ex => _log($"BepisDB shutdown failed: {ex.GetType().Name}"));
        _coordinator = new BepisDbFetchCoordinator(_sessions, _cache, _log,
            producer => _drain.RunProducerAsync(producer), SolveChallengeAsync, _shutdown.Token);
    }

    internal Task Completion => _drain.Completion;

    /// <summary>
    /// Brings the destination folder over from the SDK 1.x <c>settings.json</c>. The same file also holds the
    /// Cloudflare cookie, which is not a user setting and is read separately by <see cref="SessionCookies"/>.
    /// </summary>
    internal static void ImportLegacySettings(IPluginSettings settings, string storageDirectory, Action<string> log)
        => settings.ImportLegacy(() => LegacyPluginSettingsReader.Read(
            Path.Combine(storageDirectory, SessionCookies.LegacyFileName), [], log));

    internal Task<AuthorInfo?> GetAuthorInfoAsync(AuthorKey key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(RunSynchronous(() => _coordinator.GetAuthorInfo(key)));
    }

    internal Task<ArtworkFetchResult> FetchArtworkAsync(ArtworkId id, bool save, CancellationToken ct)
        => RunSynchronous(() => _coordinator.FetchArtworkAsync(id, save)).WaitAsync(ct);

    // One window at a time. Fetches that were challenged by the same generation share the outcome;
    // one challenged by a generation that has since been replaced just retries.
    private Task<bool> SolveChallengeAsync(long challengedGeneration, CancellationToken ct)
    {
        Task<bool> shared;
        lock (_challengeGate)
        {
            if (_sessions.CurrentGenerationId != challengedGeneration)
                return Task.FromResult(true);
            if (_challenge is null)
            {
                if (_lastChallengeFailure is { } failedAt && _time.GetUtcNow() - failedAt < ChallengeCooldown)
                    return Task.FromResult(false);
                // Off the lock and off this thread: the body takes _challengeGate again when it ends.
                _challenge = Task.Run(RunChallengeAsync);
            }
            shared = _challenge;
        }
        return shared.WaitAsync(ct);
    }

    private async Task<bool> RunChallengeAsync()
    {
        var solved = false;
        try
        {
            var cookies = await _drain.RunProducerAsync(() => _solver.SolveAsync(_shutdown.Token)).ConfigureAwait(false);
            if (cookies is null)
            {
                _log("BepisDB: the Cloudflare check was not completed.");
                return false;
            }
            ApplyChallengeResult(cookies);
            solved = true;
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _log($"BepisDB: the Cloudflare check failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
        finally
        {
            lock (_challengeGate)
            {
                if (!solved) _lastChallengeFailure = _time.GetUtcNow();
                _challenge = null;
            }
        }
    }

    private void ApplyChallengeResult(BepisDbChallengeCookies cookies)
    {
        lock (_sessionGate)
        {
            _session.CfClearanceCookie = cookies.CfClearance;
            _session.UserAgent = cookies.UserAgent;
            _sessions.Replace(_session);
            _session.Save(_storageDirectory, _log);
        }
        _log("BepisDB: Cloudflare clearance updated from the browser check.");
    }

    private T RunSynchronous<T>(Func<T> operation)
        => _drain.RunProducerAsync(() => Task.FromResult(operation())).GetAwaiter().GetResult();

    public void Dispose() => _drain.Dispose();
}
