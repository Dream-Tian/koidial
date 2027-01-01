
using System.Text.Json;
using KoiDial.Live;

namespace KoiDial.Platform;

/// <summary>
/// Records only intervals bracketed by continuous observations of the same official Codex account.
/// A process restart, missing account, clock rollback or polling gap never attributes earlier history.
/// </summary>
public sealed class CodexQuotaAttribution
{
    public const long MaximumObservationGapMs = 120_000;
    public const long RetentionMs = 30L * 24 * 60 * 60 * 1000;
    private const long MaxTimestamp = 253402300799999L;
    private const int MaximumIntervals = 30_000;
    private const int MaximumFileBytes = 5 * 1024 * 1024;

    private sealed record Interval(string AccountKey, long FromMs, long ToMs);
    private readonly string _path;
    private readonly object _gate = new();
    private readonly List<Interval> _intervals = [];
    private string? _lastKey;
    private long? _lastObservedMs;
    private long _version;
    private string? _warning;
    private bool _dirty;
    private bool _continuous;

    public CodexQuotaAttribution(string filePath)
    {
        _path = Path.GetFullPath(filePath);
        try
        {
            if (!File.Exists(_path)) return;
            if (new FileInfo(_path).Length > MaximumFileBytes) throw new IOException();
            var rows = JsonSerializer.Deserialize<Interval[]>(File.ReadAllText(_path)) ?? [];
            // Any overlapping/unsorted or malformed records make the ledger untrustworthy.
            long previousTo = -1;
            if (rows.Length > MaximumIntervals) throw new JsonException();
            foreach (var row in rows)
            {
                if (row is null || NormalizeKey(row.AccountKey) is not { } checkedKey || checkedKey != row.AccountKey ||
                    row.FromMs <= previousTo || row.FromMs <= 0 || row.ToMs <= row.FromMs ||
                    row.ToMs > MaxTimestamp) throw new JsonException();
                _intervals.Add(row);
                previousTo = row.ToMs;
            }
        }
        catch (Exception e) when (IsStorageError(e))
        {
            _intervals.Clear();
            _warning = "账号归属记录不可读取，历史账号未知。";
        }
    }

    public long Version { get { lock (_gate) return _version; } }
    public string? PersistenceWarning { get { lock (_gate) return _warning; } }

    /// <summary>Returns true when the covered intervals changed. Call with null on logout/nonofficial login.</summary>
    public bool Observe(string? accountKey, long nowMs)
    {
        lock (_gate)
        {
            var key = NormalizeKey(accountKey);
            if (nowMs <= 0 || nowMs > MaxTimestamp)
            {
                _lastKey = null;
                _lastObservedMs = null;
                _continuous = false;
                return false;
            }

            bool changed = false;
            if (_intervals.Count > 0 && _intervals[^1].ToMs > nowMs ||
                _lastObservedMs is { } oldTime && nowMs < oldTime ||
                _lastObservedMs == nowMs && _lastKey != key)
            {
                // Wall-clock rollback can make later observed identities ambiguous. Drop the
                // affected suffix rather than assigning the same time to two accounts.
                changed |= _intervals.RemoveAll(i => i.ToMs >= nowMs) > 0;
                _lastObservedMs = null;
                _lastKey = null;
                _continuous = false;
            }

            var cutoff = Math.Max(1, nowMs - RetentionMs);
            changed |= _intervals.RemoveAll(i => i.ToMs <= cutoff) > 0;
            if (_intervals.Count > 0 && _intervals[0].FromMs < cutoff)
            {
                _intervals[0] = _intervals[0] with { FromMs = cutoff };
                changed = true;
            }

            var extended = false;
            if (key is not null && key == _lastKey && _lastObservedMs is { } last &&
                nowMs > last && nowMs - last <= MaximumObservationGapMs)
            {
                if (_continuous && _intervals.Count > 0 && _intervals[^1].AccountKey == key && _intervals[^1].ToMs == last)
                    _intervals[^1] = _intervals[^1] with { ToMs = nowMs };
                else if (_intervals.Count == 0 || last > _intervals[^1].ToMs)
                    _intervals.Add(new(key, last, nowMs));
                else if (nowMs > _intervals[^1].ToMs + 1)
                    _intervals.Add(new(key, _intervals[^1].ToMs + 1, nowMs));
                extended = _intervals.Count > 0 && _intervals[^1].ToMs == nowMs;
                changed |= extended;
            }

            _continuous = extended || (_continuous && key is not null && key == _lastKey && nowMs == _lastObservedMs);
            _lastObservedMs = nowMs;
            _lastKey = key;
            if (_intervals.Count > MaximumIntervals)
            {
                _intervals.RemoveRange(0, _intervals.Count - MaximumIntervals);
                changed = true;
            }
            if (changed) { _version++; _dirty = true; }
            if (_dirty) Persist();
            return changed;
        }
    }

    public bool Covers(string accountKey, long fromMs, long toMs)
    {
        lock (_gate) return CoversCore(NormalizeKey(accountKey), fromMs, toMs);
    }

    private bool CoversCore(string? key, long from, long to)
    {
        if (key is null || from <= 0 || to < from) return false;
        int lo = 0, hi = _intervals.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (_intervals[mid].ToMs < to) lo = mid + 1;
            else hi = mid;
        }
        return lo < _intervals.Count && _intervals[lo].AccountKey == key && _intervals[lo].FromMs <= from;
    }

    /// <summary>Only history provably within this account's observed interval; no migration guesses.</summary>
    public HistoryReadResult Filter(string accountKey, HistoryReadResult history, long nowMs)
    {
        ArgumentNullException.ThrowIfNull(history);
        lock (_gate)
        {
            var key = NormalizeKey(accountKey);
            var cutoff = Math.Max(1, nowMs - RetentionMs);
            bool Known(long start, long end) => start >= cutoff && end <= nowMs && CoversCore(key, start, end);
            var responses = history.Responses.Where(r =>
                string.Equals(r.SourceId, LiveSources.Codex, StringComparison.OrdinalIgnoreCase) &&
                IsOfficialOrUnknown(r.ProviderId) &&
                Known(r.StartMs ?? r.EndMs, r.EndMs)).ToArray();
            var observations = history.QuotaObservations.Where(o =>
                string.Equals(o.SourceId, LiveSources.Codex, StringComparison.OrdinalIgnoreCase) &&
                o.WindowMinutes > 0 && o.ResetAtMs is > 0 and <= MaxTimestamp &&
                o.ObservedMs <= o.ResetAtMs.Value &&
                Known(o.ResetAtMs.Value - o.WindowMinutes * 60_000L, o.ObservedMs)).ToArray();
            return history with { Responses = responses, QuotaObservations = observations };
        }
    }

    private static bool IsOfficialOrUnknown(string? provider) =>
        string.IsNullOrWhiteSpace(provider) || provider.Trim().ToLowerInvariant() is "openai" or "openai-codex" or "chatgpt";

    private static string? NormalizeKey(string? key) =>
        key is { Length: 64 } && key.All(char.IsAsciiHexDigit) ? key.ToLowerInvariant() : null;

    private static bool IsStorageError(Exception e) =>
        e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException;

    private void Persist()
    {
        var temp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options))
            {
                JsonSerializer.Serialize(stream, _intervals);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, _path, overwrite: true);
            _warning = null;
            _dirty = false;
        }
        catch (Exception e) when (IsStorageError(e)) { _warning = "账号归属记录未能持久化，本次运行仍使用已观察的区间。"; }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception e) when (IsStorageError(e)) { }
        }
    }
}
