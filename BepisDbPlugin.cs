using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.BepisDb;

/// <summary>
/// SDK capability adapter: registers itself as the BepisDB <see cref="IArtworkSource"/> and
/// <see cref="IAuthorSource"/>. Runtime ownership and provider policy live below this boundary.
/// Name, version and description come from plugin.json, which the SDK build targets generate.
/// </summary>
public sealed class BepisDbPlugin : IPlugin, IArtworkSource, IAuthorSource
{
    private BepisDbRuntime? _runtime;
    private IPluginSettings? _settings;
    private readonly object _initializationGate = new();
    private bool _disposed;

    public string ProviderId => BepisDbFilenameParser.ProviderId;

    public ImportDestination Destination
        => new((_settings?.Get(BepisDbRuntime.DestinationFolderKey) ?? BepisDbRuntime.DefaultDestinationFolder).Trim(), false);

    /// <summary>BepisDB answers are cached on disk; there is no separate refresh path.</summary>
    public bool CanRefresh => false;

    public Task InitializeAsync(IPluginContext context, CancellationToken ct)
        => InitializeRuntime(context, solver: new BepisDbWebViewChallengeSolver(context.Browser, context.Log.Info));

    internal Task InitializeForTests(IPluginContext context, IBepisDbFetcher fetcher, IBepisDbChallengeSolver solver)
        => InitializeForTests(context, _ => fetcher, solver);

    internal Task InitializeForTests(IPluginContext context, Func<SessionCookies, IBepisDbFetcher> fetcherFactory,
        IBepisDbChallengeSolver solver, TimeSpan? disposeTimeout = null, TimeProvider? timeProvider = null)
        => InitializeRuntime(context, solver, fetcherFactory, disposeTimeout, timeProvider);

    private Task InitializeRuntime(IPluginContext context, IBepisDbChallengeSolver solver,
        Func<SessionCookies, IBepisDbFetcher>? fetcherFactory = null, TimeSpan? disposeTimeout = null,
        TimeProvider? timeProvider = null)
    {
        lock (_initializationGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_runtime is not null)
                throw new InvalidOperationException("BepisDB is already initialized.");

            Action<string> log = context.Log.Info;
            context.Settings.Define(
            [
                new SettingDefinition(BepisDbRuntime.DestinationFolderKey, "Destination folder",
                    "Folder inserted below the organized import subfolder. Leave empty to skip the provider folder.",
                    SettingKind.Text, BepisDbRuntime.DefaultDestinationFolder),
            ]);
            BepisDbRuntime.ImportLegacySettings(context.Settings, context.StorageDirectory, context.Log.Warn);
            _settings = context.Settings;
            _runtime = new BepisDbRuntime(context.StorageDirectory, log, solver, fetcherFactory, disposeTimeout, timeProvider);
            context.Register<IArtworkSource>(this);
            context.Register<IAuthorSource>(this);
        }
        return Task.CompletedTask;
    }

    ArtworkId? IArtworkSource.TryParseFilename(string fileName) => BepisDbFilenameParser.TryParse(fileName);
    ArtworkId? IArtworkSource.TryParseFolderName(string folderName) => BepisDbFilenameParser.TryParseFolder(folderName);
    public ArtworkId? TryParseUrl(string url) => BepisDbFilenameParser.TryParseUrl(url);
    public string GetArtworkUrl(ArtworkId id) => BepisDbCardMapper.GetArtworkUrl(id);

    public async Task<ArtworkFetchResult> FetchAsync(ArtworkId id, ArtworkFetchOptions options, CancellationToken ct)
    {
        var runtime = GetRuntime();
        if (runtime is null) return ArtworkFetchResult.Failed;
        try
        {
            return await runtime.FetchArtworkAsync(id, options.PersistLocally, ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Shutting down: report it as the caller's cancellation when they asked, otherwise as no answer.
            ct.ThrowIfCancellationRequested();
            return ArtworkFetchResult.Failed;
        }
    }

    ParsedAuthor? IAuthorSource.TryParseFolderName(string folderName) => BepisDbAuthorFolderNameParser.TryParse(folderName);
    public string GetProfileUrl(AuthorKey key) => BepisDbCardMapper.GetProfileUrl(key);

    /// <summary>BepisDB authors come from artwork metadata; there is no independent author refresh API.</summary>
    public Task<AuthorInfo?> GetAuthorAsync(AuthorKey key, bool forceRefresh, CancellationToken ct)
    {
        var runtime = GetRuntime();
        ct.ThrowIfCancellationRequested();
        return runtime?.GetAuthorInfoAsync(key, ct) ?? Task.FromResult<AuthorInfo?>(null);
    }

    private BepisDbRuntime? GetRuntime()
    {
        lock (_initializationGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _runtime;
        }
    }

    public async ValueTask DisposeAsync()
    {
        BepisDbRuntime? runtime;
        lock (_initializationGate)
        {
            _disposed = true;
            runtime = _runtime;
        }
        // Dispose waits for in-flight work up to its own deadline; keep that off the host's thread.
        if (runtime is not null)
            await Task.Run(runtime.Dispose).ConfigureAwait(false);
    }
}
