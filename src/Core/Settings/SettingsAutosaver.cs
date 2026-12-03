namespace FallingStar.Settings;

/// <summary>
/// Saves settings after changes settle. <see cref="Observe"/> is meant to run every frame: it compares values
/// field by field (no serialisation, no allocation) and writes only once a change has been quiet for
/// <see cref="DebounceSeconds"/>. A failed write is retried after <see cref="RetrySeconds"/>.
/// </summary>
public sealed class SettingsAutosaver
{
    public const double DebounceSeconds = 1.0;
    public const double RetrySeconds = 5.0;

    private readonly string _path;
    private readonly FallingStarSettings _saved;
    private readonly FallingStarSettings _observed;
    private bool _dirty;
    private double _changedAt;
    private double _retryAfter;

    /// <param name="path">Settings file.</param>
    /// <param name="baseline">The values currently on disk (or the defaults when there is no file).</param>
    public SettingsAutosaver(string path, FallingStarSettings baseline)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(baseline);
        _path = path;
        _saved = baseline.Clone();
        _observed = baseline.Clone();
    }

    /// <summary>The last write error, or null after a successful write.</summary>
    public string? LastError { get; private set; }

    /// <summary>True while a change has not been written yet.</summary>
    public bool HasPendingChanges => _dirty;

    /// <summary>Number of successful writes.</summary>
    public int SaveCount { get; private set; }

    /// <summary>Notes any change and writes it once it has been quiet for a second.</summary>
    /// <param name="settings">The live settings object.</param>
    /// <param name="monotonicSeconds">A monotonic clock in seconds.</param>
    /// <returns>True when this call wrote the file.</returns>
    public bool Observe(FallingStarSettings settings, double monotonicSeconds)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.PersistedEquals(_observed))
        {
            _observed.CopyFrom(settings);
            _changedAt = monotonicSeconds;
            _retryAfter = double.NegativeInfinity;
            _dirty = !settings.PersistedEquals(_saved);
        }

        if (!_dirty || !double.IsFinite(monotonicSeconds)
            || monotonicSeconds - _changedAt < DebounceSeconds
            || monotonicSeconds < _retryAfter)
        {
            return false;
        }

        return TrySave(settings, monotonicSeconds);
    }

    /// <summary>Writes any unsaved change now (shutdown, restart).</summary>
    /// <returns>False when a write was needed and failed (see <see cref="LastError"/>).</returns>
    public bool Flush(FallingStarSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.PersistedEquals(_saved)) _dirty = true;
        return !_dirty || TrySave(settings, double.NegativeInfinity);
    }

    private bool TrySave(FallingStarSettings settings, double monotonicSeconds)
    {
        try
        {
            SettingsFile.Save(settings, _path);
            _saved.CopyFrom(settings);
            _observed.CopyFrom(settings);
            _dirty = false;
            LastError = null;
            SaveCount++;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
            or System.Text.Json.JsonException)
        {
            LastError = error.Message;
            _retryAfter = monotonicSeconds + RetrySeconds;
            return false;
        }
    }
}
