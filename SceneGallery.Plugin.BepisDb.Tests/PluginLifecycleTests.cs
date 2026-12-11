using System.Text.Json;
using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.BepisDb.Tests;

public sealed class PluginLifecycleTests
{
    private const string ProbeId = "KKSCENE_999";

    [Fact]
    public async Task DisposeBeforeInitialize_RejectsStatefulFallbacks()
    {
        await using var plugin = new BepisDbPlugin();
        await plugin.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => plugin.FetchAsync(
            new ArtworkId("bepisdb", "KKSCENE_123"), new ArtworkFetchOptions(), CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => plugin.GetAuthorAsync(
            new AuthorKey("bepisdb", "5"), false, CancellationToken.None));
    }

    [Fact]
    public async Task BeforeInitialize_PreservesOrdinaryFallbacks()
    {
        await using var plugin = new BepisDbPlugin();
        Assert.Equal(ArtworkFetchResult.Failed, await plugin.FetchAsync(
            new ArtworkId("bepisdb", "KKSCENE_123"), new ArtworkFetchOptions(), CancellationToken.None));
        Assert.Null(await plugin.GetAuthorAsync(new AuthorKey("bepisdb", "5"), false, CancellationToken.None));
        Assert.Equal(new ImportDestination("BepisDB", false), plugin.Destination);
        Assert.False(plugin.CanRefresh);
    }

    [Fact]
    public async Task DisposeBeforeInitialize_RejectsInitializationWithoutConstructingTransport()
    {
        using var context = new FakePluginContext();
        await using var plugin = new BepisDbPlugin();
        await plugin.DisposeAsync();
        // Initialization throws before it awaits, so the throw is synchronous on this thread.
        Assert.Throws<ObjectDisposedException>(() =>
        {
            _ = plugin.InitializeForTests(context,
                _ => throw new InvalidOperationException("A disposed plugin must not construct a transport."), new FakeSolver());
        });
        Assert.Empty(context.Registered);
    }

    [Fact]
    public async Task InitializedPlugin_RejectsRepeatedInitializationWithoutReplacingItsOwner()
    {
        using var context = new Context();
        var constructed = false;
        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = context.Plugin.InitializeForTests(context.PluginContext,
                _ => { constructed = true; return new ControlledFetcher(); }, new FakeSolver());
        });
        Assert.False(constructed);
        Assert.Equal(0, context.Fetcher(0).DisposeCount);
        await context.Plugin.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() =>
        {
            _ = context.Plugin.InitializeForTests(context.PluginContext,
                _ => { constructed = true; return new ControlledFetcher(); }, new FakeSolver());
        });
        Assert.False(constructed);
        Assert.Equal(1, context.Fetcher(0).DisposeCount);
    }

    [Fact]
    public void Initialize_RegistersOneObjectAsArtworkAndAuthorSource()
    {
        using var context = new Context();
        Assert.Equal([typeof(IArtworkSource), typeof(IAuthorSource)], context.PluginContext.RegisteredAs);
        Assert.All(context.PluginContext.Registered, capability => Assert.Same(context.Plugin, capability));
        Assert.Equal("bepisdb", context.Plugin.ProviderId);
    }

    [Fact]
    public async Task ChallengeRequired_SolvesOnceAndRetriesOnTheNewSession()
    {
        using var context = new Context();
        context.Fetcher(0).Results["123"].SetResult(BepisDbFetchResult.ChallengeRequired);
        context.Solver.Next = new BepisDbChallengeCookies("new-cookie", "new-agent");

        var pending = context.FetchAsync();
        await context.Solver.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        context.Solver.Release();
        var retried = await context.WaitForFetcherAsync(1);
        retried.Results["123"].SetResult(BepisDbFetchResult.Found(Card("after check")));

        var result = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(ArtworkFetchStatus.Found, result.Status);
        Assert.Equal("after check", result.Info!.Title);
        Assert.Equal(1, context.Solver.Calls);
        Assert.Equal(1, context.Fetcher(0).DisposeCount);
        Assert.Equal("new-cookie", context.Snapshot(1).CfClearanceCookie);
        Assert.Equal("new-agent", context.Snapshot(1).UserAgent);
    }

    [Fact]
    public async Task ChallengeRequired_ConcurrentFetchesShareOneCheck()
    {
        using var context = new Context();
        context.Fetcher(0).Results["123"].SetResult(BepisDbFetchResult.ChallengeRequired);
        context.Fetcher(0).Results["124"].SetResult(BepisDbFetchResult.ChallengeRequired);
        context.Solver.Next = new BepisDbChallengeCookies("new-cookie", "new-agent");

        var first = context.FetchAsync("KKSCENE_123");
        var second = context.FetchAsync("KKSCENE_124");
        await context.Solver.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Context.WaitUntilAsync(() => context.Fetcher(0).FetchCount == 2);
        context.Solver.Release();
        var retried = await context.WaitForFetcherAsync(1);
        retried.Results["123"].SetResult(BepisDbFetchResult.Found(Card("one")));
        retried.Results["124"].SetResult(BepisDbFetchResult.Found(Card("two")));

        Assert.Equal(ArtworkFetchStatus.Found, (await first.WaitAsync(TimeSpan.FromSeconds(2))).Status);
        Assert.Equal(ArtworkFetchStatus.Found, (await second.WaitAsync(TimeSpan.FromSeconds(2))).Status);
        Assert.Equal(1, context.Solver.Calls);
        Assert.Equal(2, context.FetcherCount);
    }

    [Fact]
    public async Task ChallengeStillRequiredAfterCheck_FailsWithoutAskingAgain()
    {
        using var context = new Context();
        context.Fetcher(0).Results["123"].SetResult(BepisDbFetchResult.ChallengeRequired);
        context.Solver.Next = new BepisDbChallengeCookies("new-cookie", "new-agent");

        var pending = context.FetchAsync();
        await context.Solver.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        context.Solver.Release();
        var retried = await context.WaitForFetcherAsync(1);
        retried.Results["123"].SetResult(BepisDbFetchResult.ChallengeRequired);

        Assert.Equal(ArtworkFetchResult.Failed, await pending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, context.Solver.Calls);
    }

    [Fact]
    public async Task ChallengeNotCompleted_FailsAndDoesNotReopenTheWindowDuringCooldown()
    {
        using var context = new Context();
        foreach (var id in new[] { "123", "124", "125" })
            context.Fetcher(0).Results[id].SetResult(BepisDbFetchResult.ChallengeRequired);
        context.Solver.Next = null;

        var first = context.FetchAsync("KKSCENE_123");
        await context.Solver.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        context.Solver.Release();
        Assert.Equal(ArtworkFetchResult.Failed, await first.WaitAsync(TimeSpan.FromSeconds(2)));

        Assert.Equal(ArtworkFetchResult.Failed, await context.FetchAsync("KKSCENE_124").WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, context.Solver.Calls);

        context.Time.Advance(BepisDbRuntime.ChallengeCooldown + TimeSpan.FromSeconds(1));
        context.Solver.Reset();
        var third = context.FetchAsync("KKSCENE_125");
        await context.Solver.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        context.Solver.Release();
        Assert.Equal(ArtworkFetchResult.Failed, await third.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(2, context.Solver.Calls);
    }

    [Fact]
    public async Task ChallengeSolverFailure_IsLoggedAndReportedAsFailed()
    {
        using var context = new Context();
        context.Fetcher(0).Results["123"].SetResult(BepisDbFetchResult.ChallengeRequired);
        context.Solver.Throw = new InvalidOperationException("browser exploded");

        var pending = context.FetchAsync();
        await context.Solver.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        context.Solver.Release();

        Assert.Equal(ArtworkFetchResult.Failed, await pending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Contains(context.PluginContext.Log.Messages, message => message.Contains("browser exploded"));
    }

    [Fact]
    public async Task NotFound_IsReportedAsGoneAndNothingIsCached()
    {
        using var context = new Context();
        context.Fetcher(0).Results["123"].SetResult(BepisDbFetchResult.NotFound);
        Assert.Equal(ArtworkFetchResult.Gone, await context.FetchAsync());
        await context.Plugin.DisposeAsync();
        Assert.False(File.Exists(Path.Combine(context.Directory, "artworks.json")));
    }

    [Fact]
    public async Task TransportFailure_IsReportedAsFailed()
    {
        using var context = new Context();
        context.Fetcher(0).Results["123"].SetResult(BepisDbFetchResult.Failed);
        Assert.Equal(ArtworkFetchResult.Failed, await context.FetchAsync());
    }

    [Fact]
    public async Task CookieReplacement_KeepsOldFetcherAliveUntilItsProducerFinishes()
    {
        using var context = new Context();
        var old = context.Fetcher(0);
        var pending = context.FetchAsync();
        await context.ReplaceCookiesAsync();
        try
        {
            Assert.Equal(0, old.DisposeCount);
        }
        finally
        {
            old.Results["123"].TrySetResult(BepisDbFetchResult.Found(Card("old")));
        }
        Assert.Equal(ArtworkFetchStatus.Found, (await pending).Status);
        Assert.Equal(1, old.DisposeCount);
        Assert.Equal(0, context.Fetcher(1).DisposeCount);
    }

    [Fact]
    public async Task CookieReplacement_NewCallerDoesNotJoinOldSessionFetch()
    {
        using var context = new Context();
        var old = context.Fetcher(0);
        var first = context.FetchAsync();
        await context.ReplaceCookiesAsync();
        context.Fetcher(1).Results["123"].SetResult(BepisDbFetchResult.Found(Card("new")));
        try
        {
            var second = await context.FetchAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("new", second.Info?.Title);
            Assert.Equal(1, context.Fetcher(1).FetchCountFor("123"));
        }
        finally
        {
            old.Results["123"].TrySetResult(BepisDbFetchResult.Found(Card("old")));
            await first;
        }
        Assert.Equal("new", (await context.FetchAsync()).Info?.Title);
    }

    [Fact]
    public async Task Dispose_ProducerOutlivingDeadlineStillPersistsItsFinalResult()
    {
        using var context = new Context();
        var pending = context.FetchAsync();
        await context.Plugin.DisposeAsync();
        Assert.Equal(1, context.Fetcher(0).DisposeCount);
        context.Fetcher(0).Results["123"].SetResult(BepisDbFetchResult.Found(Card("completed after shutdown")));
        Assert.Equal(ArtworkFetchStatus.Found, (await pending).Status);
        var path = Path.Combine(context.Directory, "artworks.json");
        Assert.True(File.Exists(path), "The last producer must flush before cache disposal.");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("completed after shutdown", document.RootElement.GetProperty("KKSCENE_123").GetProperty("Title").GetString());
    }

    [Fact]
    public async Task Dispose_RejectsNewProducers()
    {
        using var context = new Context();
        await context.Plugin.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => context.FetchAsync());
        Assert.Equal(0, context.Fetcher(0).FetchCount);
    }

    [Fact]
    public async Task PreviewThenSave_PromotesWithoutAnotherNetworkRequest()
    {
        using var context = new Context();
        context.Fetcher(0).Results["123"].SetResult(BepisDbFetchResult.Found(Card("preview")));
        Assert.False((await context.FetchAsync(save: false)).Info!.IsSavedLocally);
        Assert.False(File.Exists(Path.Combine(context.Directory, "artworks.json")));
        Assert.True((await context.FetchAsync(save: true)).Info!.IsSavedLocally);
        Assert.Equal(1, context.Fetcher(0).FetchCount);
        await context.Plugin.DisposeAsync();
        Assert.Contains("preview", File.ReadAllText(Path.Combine(context.Directory, "artworks.json")));
    }

    [Fact]
    public async Task AuthorLookup_UsesCachedUploaderAndDoesNotFetchForForceRefresh()
    {
        using var context = new Context();
        context.Fetcher(0).Results["123"].SetResult(BepisDbFetchResult.Found(Card("artwork")));
        await context.FetchAsync();
        var author = await context.Plugin.GetAuthorAsync(new AuthorKey("bepisdb", "5"), true, CancellationToken.None);
        Assert.Equal("artist", author?.Name);
        Assert.Equal(1, context.Fetcher(0).FetchCount);
    }

    [Fact]
    public async Task CookieReplacement_MultipleRetirementsDisposeEachTransportExactlyOnce()
    {
        using var context = new Context();
        var pending = context.FetchAsync();
        await context.ReplaceCookiesAsync();
        await context.ReplaceCookiesAsync();
        Assert.Equal(0, context.Fetcher(0).DisposeCount);
        Assert.Equal(1, context.Fetcher(1).DisposeCount);
        Assert.Equal(0, context.Fetcher(2).DisposeCount);
        context.Fetcher(0).Results["123"].SetResult(BepisDbFetchResult.Found(Card("retired")));
        Assert.False((await pending).Info!.IsSavedLocally);
        await context.Plugin.DisposeAsync();
        await context.Plugin.DisposeAsync();
        for (var index = 0; index < context.FetcherCount; index++)
            Assert.Equal(1, context.Fetcher(index).DisposeCount);
    }

    [Fact]
    public async Task CookieReplacement_PassesDetachedSnapshotsToTransport()
    {
        using var context = new Context();
        await context.ReplaceCookiesAsync();
        Assert.Equal("initial-cookie", context.Snapshot(0).CfClearanceCookie);
        Assert.Equal("new-cookie", context.Snapshot(1).CfClearanceCookie);
        Assert.NotSame(context.Snapshot(0), context.Snapshot(1));
    }

    [Fact]
    public async Task OldCacheWithoutTitle_IsRefetchedAndKeepsExistingJsonSchema()
    {
        var legacy = new ArtworkDiskCache.CachedArtwork("old artist", "5", null, "KKSCENE", null, 0, DateTimeOffset.UtcNow, false);
        using var context = new Context(legacy);
        context.Fetcher(0).Results["123"].SetResult(BepisDbFetchResult.Found(Card("refetched")));
        Assert.Equal("refetched", (await context.FetchAsync()).Info?.Title);
        Assert.Equal(1, context.Fetcher(0).FetchCount);
        await context.Plugin.DisposeAsync();
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(context.Directory, "artworks.json")));
        var entry = document.RootElement.GetProperty("KKSCENE_123");
        Assert.Equal("artist", entry.GetProperty("UploaderName").GetString());
        Assert.False(entry.GetProperty("Failed").GetBoolean());
    }

    [Fact]
    public async Task Dispose_RejectsFurtherCookieReplacement()
    {
        using var context = new Context();
        await context.Plugin.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => context.FetchAsync(ProbeId));
        Assert.Equal(1, context.FetcherCount);
    }

    internal static BepisDbCardData Card(string title) => new()
    {
        Id = 123,
        CardType = "KKSCENE",
        CustomName = title,
        Uploader = new BepisDbUploader { Id = 5, Username = "artist" },
    };

    /// <summary>
    /// Answers each numeric id from a TaskCompletionSource the test controls, ignoring cancellation to
    /// model a delayed producer. The probe id always asks for a check, which is how tests replace cookies.
    /// </summary>
    private sealed class ControlledFetcher : IBepisDbFetcher
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, int> _counts = [];
        internal Dictionary<string, TaskCompletionSource<BepisDbFetchResult>> Results { get; } = new()
        {
            ["123"] = Source(),
            ["124"] = Source(),
            ["125"] = Source(),
        };
        internal int DisposeCount;
        internal int FetchCount;

        internal int FetchCountFor(string numericId) { lock (_gate) return _counts.GetValueOrDefault(numericId); }

        private static TaskCompletionSource<BepisDbFetchResult> Source() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<BepisDbFetchResult> FetchCardAsync(string cardType, string numericId, CancellationToken ct)
        {
            Interlocked.Increment(ref FetchCount);
            lock (_gate) _counts[numericId] = _counts.GetValueOrDefault(numericId) + 1;
            if (numericId == "999") return Task.FromResult(BepisDbFetchResult.ChallengeRequired);
            return Results[numericId].Task;
        }

        public void Dispose() => Interlocked.Increment(ref DisposeCount);
    }

    private sealed class FakeSolver : IBepisDbChallengeSolver
    {
        private TaskCompletionSource _gate = New();
        internal TaskCompletionSource Started { get; private set; } = New();
        internal BepisDbChallengeCookies? Next { get; set; }
        internal Exception? Throw { get; set; }
        internal int Calls;

        private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Release() => _gate.TrySetResult();

        internal void Reset() { _gate = New(); Started = New(); }

        public async Task<BepisDbChallengeCookies?> SolveAsync(CancellationToken ct)
        {
            var gate = _gate;
            Interlocked.Increment(ref Calls);
            Started.TrySetResult();
            await gate.Task.WaitAsync(ct);
            if (Throw is not null) throw Throw;
            return Next;
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 25, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan by) => _now += by;
    }

    private sealed class Context : IDisposable
    {
        private readonly List<ControlledFetcher> _fetchers = [];
        private readonly List<SessionCookies> _snapshots = [];

        internal string Directory => PluginContext.StorageDirectory;
        internal FakePluginContext PluginContext { get; } = new();
        internal BepisDbPlugin Plugin { get; } = new();
        internal FakeSolver Solver { get; } = new();
        internal ManualTime Time { get; } = new();
        internal int FetcherCount { get { lock (_fetchers) return _fetchers.Count; } }

        internal Context(ArtworkDiskCache.CachedArtwork? legacy = null)
        {
            File.WriteAllText(Path.Combine(Directory, "settings.json"), "{\"cfClearanceCookie\":\"initial-cookie\"}");
            if (legacy is not null)
                File.WriteAllText(Path.Combine(Directory, "artworks.json"), JsonSerializer.Serialize(new Dictionary<string, ArtworkDiskCache.CachedArtwork> { ["KKSCENE_123"] = legacy }));
            Plugin.InitializeForTests(PluginContext, session =>
            {
                var fetcher = new ControlledFetcher();
                lock (_fetchers)
                {
                    _snapshots.Add(session);
                    _fetchers.Add(fetcher);
                }
                return fetcher;
            }, Solver, TimeSpan.FromMilliseconds(25), Time);
        }

        internal ControlledFetcher Fetcher(int index) { lock (_fetchers) return _fetchers[index]; }

        internal SessionCookies Snapshot(int index) { lock (_fetchers) return _snapshots[index]; }

        internal async Task<ControlledFetcher> WaitForFetcherAsync(int index)
        {
            await WaitUntilAsync(() => FetcherCount > index);
            return Fetcher(index);
        }

        internal static async Task WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition was not reached.");
                await Task.Delay(5);
            }
        }

        internal Task<ArtworkFetchResult> FetchAsync(string id = "KKSCENE_123", bool save = true)
            => Plugin.FetchAsync(new ArtworkId("bepisdb", id), new ArtworkFetchOptions(PersistLocally: save), CancellationToken.None);

        internal Task<ArtworkFetchResult> FetchAsync(bool save) => FetchAsync("KKSCENE_123", save);

        /// <summary>Makes the current session ask for a check and answers it with new cookies, which replaces the session.</summary>
        internal async Task ReplaceCookiesAsync()
        {
            Solver.Next = new BepisDbChallengeCookies("new-cookie", "test-agent");
            Solver.Reset();
            var probe = FetchAsync(ProbeId);
            await Solver.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Solver.Release();
            // The retry on the new session is challenged again, so the probe itself fails; the session is replaced.
            Assert.Equal(ArtworkFetchResult.Failed, await probe.WaitAsync(TimeSpan.FromSeconds(2)));
        }

        public void Dispose()
        {
            lock (_fetchers)
            {
                foreach (var fetcher in _fetchers)
                    foreach (var result in fetcher.Results.Values)
                        result.TrySetResult(BepisDbFetchResult.Failed);
            }
            Solver.Release();
            Plugin.DisposeAsync().AsTask().GetAwaiter().GetResult();
            PluginContext.Dispose();
        }
    }
}
