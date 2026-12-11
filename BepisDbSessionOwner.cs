namespace SceneGallery.Plugin.BepisDb;

/// <summary>
/// Owns cookie generations and fetcher leases. Replacing cookies retires a transport;
/// normal retirement waits for its last lease, while plugin shutdown may force teardown.
/// A generation is current until the next <see cref="Replace"/>; only the current one may publish.
/// </summary>
internal sealed class BepisDbSessionOwner : IDisposable
{
    private readonly object _gate = new();
    private readonly Func<SessionCookies, IBepisDbFetcher> _factory;
    private readonly HashSet<Generation> _generations = [];
    private Generation? _current;
    private long _nextGeneration;
    private bool _disposed;

    internal BepisDbSessionOwner(SessionCookies session, Func<SessionCookies, IBepisDbFetcher> factory)
    {
        _factory = factory;
        Replace(session);
    }

    internal long CurrentGenerationId
    {
        get { lock (_gate) return _current?.Id ?? 0; }
    }

    internal void Replace(SessionCookies session)
    {
        IBepisDbFetcher? retired = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // The factory receives a detached snapshot, never the mutable session.
            var next = new Generation(++_nextGeneration)
            {
                Fetcher = _factory(session.Clone()),
            };
            var previous = _current;
            _current = next;
            _generations.Add(next);
            if (previous is not null)
            {
                previous.Retired = true;
                if (previous.LeaseCount == 0)
                    retired = TakeForDisposal(previous);
            }
        }
        retired?.Dispose();
    }

    internal Lease Acquire()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var generation = _current!;
            generation.LeaseCount++;
            return new Lease(this, generation);
        }
    }

    // Checking generation and publishing provider state form one synchronous operation.
    // An admitted producer may still publish after shutdown while persistence disposal is deferred.
    internal bool TryPublish(Lease lease, Action publish)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, lease.Session)) return false;
            publish();
            return true;
        }
    }

    private void Release(Generation generation)
    {
        IBepisDbFetcher? retired = null;
        lock (_gate)
        {
            generation.LeaseCount--;
            if (generation.LeaseCount == 0 && generation.Retired)
                retired = TakeForDisposal(generation);
        }
        retired?.Dispose();
    }

    private IBepisDbFetcher? TakeForDisposal(Generation generation)
    {
        if (generation.Disposed) return null;
        generation.Disposed = true;
        _generations.Remove(generation);
        return generation.Fetcher;
    }

    public void Dispose()
    {
        List<IBepisDbFetcher> fetchers;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            fetchers = _generations.Select(generation =>
            {
                generation.Retired = true;
                generation.Disposed = true;
                return generation.Fetcher;
            }).ToList();
            _generations.Clear();
        }
        // Teardown must not run while holding the session or operation-count lock.
        List<Exception>? failures = null;
        foreach (var fetcher in fetchers)
        {
            try { fetcher.Dispose(); }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }
        if (failures is not null) throw new AggregateException("BepisDB transport teardown failed.", failures);
    }

    internal sealed class Generation(long id)
    {
        internal long Id { get; } = id;
        internal IBepisDbFetcher Fetcher { get; set; } = null!;
        internal int LeaseCount;
        internal bool Retired;
        internal bool Disposed;
    }

    internal sealed class Lease(BepisDbSessionOwner owner, Generation session) : IDisposable
    {
        private BepisDbSessionOwner? _owner = owner;
        internal Generation Session { get; } = session;
        internal long GenerationId => Session.Id;
        internal IBepisDbFetcher Fetcher => Session.Fetcher;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(Session);
    }
}
