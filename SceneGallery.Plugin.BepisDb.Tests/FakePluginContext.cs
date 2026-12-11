using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.BepisDb.Tests;

/// <summary>An <see cref="IPluginContext"/> with a real storage directory, an in-memory settings store, and a recorded log. Browser profiles and user interaction are not used by the tested paths and fail loudly if touched.</summary>
internal sealed class FakePluginContext : IPluginContext, IDisposable
{
    private readonly CancellationTokenSource _stopping = new();

    internal FakePluginContext()
    {
        StorageDirectory = Path.Combine(Path.GetTempPath(), "BepisDbTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(StorageDirectory);
    }

    public PluginManifest Manifest { get; } = new(
        "bepisdb", "BepisDB", "0.0.0-test", null, null, new Version(2, 0), new Version(1, 0),
        [new BrowserProfileSlot("account", "bepisdb", false)]);

    public string StorageDirectory { get; }

    public string Language => "en-US";

    public RecordingLog Log { get; } = new();

    IPluginLog IPluginContext.Log => Log;

    public FakeSettings Settings { get; } = new();

    IPluginSettings IPluginContext.Settings => Settings;

    public IUserInteraction User => throw new NotSupportedException();

    public IBrowserProfiles Browser => throw new NotSupportedException();

    public CancellationToken Stopping => _stopping.Token;

    public List<IPluginCapability> Registered { get; } = [];

    public List<Type> RegisteredAs { get; } = [];

    public void Register<T>(T capability) where T : class, IPluginCapability
    {
        Registered.Add(capability);
        RegisteredAs.Add(typeof(T));
    }

    public void AddAction(PluginAction action) => throw new NotSupportedException();

    public void Dispose()
    {
        _stopping.Dispose();
        try { Directory.Delete(StorageDirectory, recursive: true); } catch (IOException) { }
    }

    internal sealed class RecordingLog : IPluginLog
    {
        public List<string> Messages { get; } = [];

        public void Info(string message) { lock (Messages) Messages.Add(message); }

        public void Warn(string message) { lock (Messages) Messages.Add(message); }

        public void Error(string message, Exception? exception = null) { lock (Messages) Messages.Add(message); }
    }

    /// <summary>Follows the host's contract: legacy values are imported once, only for defined keys, and only when nothing is stored yet.</summary>
    internal sealed class FakeSettings : IPluginSettings
    {
        private readonly Dictionary<string, SettingDefinition> _definitions = [];
        private readonly Dictionary<string, string?> _values = [];

        public IReadOnlyCollection<SettingDefinition> Definitions => _definitions.Values;

        public int LegacyReads { get; private set; }

        public void Define(IReadOnlyList<SettingDefinition> definitions)
        {
            foreach (var definition in definitions)
                _definitions[definition.Key] = definition;
        }

        public void ImportLegacy(Func<IReadOnlyDictionary<string, string?>?> readLegacy)
        {
            if (_values.Count > 0) return;
            LegacyReads++;
            var legacy = readLegacy();
            if (legacy is null) return;
            foreach (var (key, value) in legacy)
                if (_definitions.ContainsKey(key))
                    _values[key] = value;
        }

        public string? Get(string key)
            => _values.TryGetValue(key, out var value) ? value
                : _definitions.TryGetValue(key, out var definition) ? definition.DefaultValue : null;

        public void Set(string key, string? value)
        {
            _values[key] = value;
            Changed?.Invoke(key);
        }

        public event Action<string>? Changed;
    }
}
