
using System.Text.Json;
using KoiDial.Live;

namespace KoiDial.Platform;

/// <summary>
/// Records automatic intervals bracketed by continuous observations of the same official Codex account.
/// Explicit user confirmations are separate, revocable assertions, never inferred from a login.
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
    private readonly string _manualPath;
    private readonly object _gate = new();
    private readonly List<Interval> _intervals = [];
    private List<Interval> _manual = [];
    private bool _manualDirty;
    private string? _manualWarning;
    private string? _lastKey;
    private long? _lastObservedMs;
    private long _version;
    private string? _warning;
    private bool _dirty;
    private bool _continuous;

    public CodexQuotaAttribution(string filePath)
    {
        _path = Path.GetFullPath(filePath);
        _manualPath = _path + ".confirmed.json";
        try { _intervals.AddRange(LoadIntervals(_path)); }
        catch (Exception e) when (IsStorageError(e))
        {
            _warning = "账号归属记录不可读取，历史账号未知。";
        }
        try
        {
            _manual = LoadIntervals(_manualPath).Where(row =>
                !HasConflict(_intervals, row.AccountKey, row.FromMs, row.ToMs)).ToList();
        }
        catch (Exception e) when (IsStorageError(e))
        {
            _manualWarning = "手动归属记录不可读取，未计入其金额。";
        }
    }

    private static List<Interval> LoadIntervals(string path)
    {
        if (!File.Exists(path)) return [];
        if (new FileInfo(path).Length > MaximumFileBytes) throw new IOException();
        var rows = JsonSerializer.Deserialize<Interval[]>(File.ReadAllText(path)) ?? [];
        long previousTo = -1;
        if (rows.Length > MaximumIntervals) throw new JsonException();
        foreach (var row in rows)
        {
            if (row is null || NormalizeKey(row.AccountKey) is not { } checkedKey || checkedKey != row.AccountKey ||
                row.FromMs <= previousTo || row.FromMs <= 0 || row.ToMs <= row.FromMs ||
                row.ToMs > MaxTimestamp) throw new JsonException();
            previousTo = row.ToMs;
        }
        return rows.ToList();
    }

    public long Version { get { lock (_gate) return _version; } }
    public string? PersistenceWarning { get { lock (_gate) return _warning ?? _manualWarning; } }

    public IReadOnlyList<(long FromMs, long ToMs)> ManualRanges(string accountKey, long nowMs)
    {
        lock (_gate)
            return _manual.Where(i => i.AccountKey == NormalizeKey(accountKey) && i.ToMs > nowMs - RetentionMs && i.ToMs <= nowMs)
                .Select(i => (Math.Max(i.FromMs, nowMs - RetentionMs), i.ToMs)).ToArray();
    }

    // This does not change the automatic observation ledger or claim any future interval.
    // It is intentionally a separate file: old versions cannot mistake the user assertion for observation.
    public bool TryConfirmHistory(string accountKey, long fromMs, long toMs, long nowMs, out string? error)
    {
        lock (_gate)
        {
            var key = NormalizeKey(accountKey);
            if (key is null || key != _lastKey || _lastObservedMs is not { } observed ||
                nowMs < observed || nowMs - observed > MaximumObservationGapMs)
            {
                error = "当前官方账号未确认或已切换，请刷新配额后重试。";
                return false;
            }
            if (nowMs <= 0 || nowMs > MaxTimestamp || fromMs < Math.Max(1, nowMs - RetentionMs)
                || fromMs >= toMs || toMs > nowMs)
            {
                error = "只能确认最近 30 天内、已经发生的时间段。";
                return false;
            }
            if (HasConflict(_intervals, key, fromMs, toMs) || HasConflict(_manual, key, fromMs, toMs))
            {
                error = "所选时间段包含其他已确认账号的记录，请选择不冲突的时段；不会覆盖原归属。";
                return false;
            }
            var next = new List<Interval>();
            var rows = _manual.Where(i => i.ToMs > nowMs - RetentionMs)
                .Append(new Interval(key, fromMs, toMs)).OrderBy(i => i.FromMs);
            foreach (var row in rows)
            {
                if (next.Count > 0 && next[^1].AccountKey == row.AccountKey && row.FromMs <= next[^1].ToMs)
                    next[^1] = next[^1] with { ToMs = Math.Max(next[^1].ToMs, row.ToMs) };
                else next.Add(row);
            }
            return CommitManual(next, out error);
        }
    }

    public bool TryRevokeHistory(string accountKey, out string? error)
    {
        lock (_gate)
        {
            var key = NormalizeKey(accountKey);
            if (key is null || key != _lastKey)
            {
                error = "当前官方账号未确认或已切换，请刷新配额后重试。";
                return false;
            }
            return CommitManual(_manual.Where(i => i.AccountKey != key).ToList(), out error);
        }
    }

    private bool CommitManual(List<Interval> next, out string? error)
    {
        if (next.Count > MaximumIntervals)
        {
            error = "手动归属记录过多，请先撤销不需要的记录。";
            return false;
        }
        if (!SaveIntervals(_manualPath, next))
        {
            error = "手动归属记录未能保存，原来的归属未更改。";
            return false;
        }
        _manual = next;
        _manualDirty = false;
        _manualWarning = null;
        _version++;
        error = null;
        return true;
    }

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
                _manual.Count > 0 && _manual[^1].ToMs > nowMs ||
                _lastObservedMs is { } oldTime && nowMs < oldTime ||
                _lastObservedMs == nowMs && _lastKey != key)
            {
                // Wall-clock rollback can make later observed identities ambiguous. Drop the
                // affected suffix rather than assigning the same time to two accounts.
                changed |= _intervals.RemoveAll(i => i.ToMs >= nowMs) > 0;
                if (_manual.RemoveAll(i => i.ToMs >= nowMs) > 0) _manualDirty = true;
                _lastObservedMs = null;
                _lastKey = null;
                _continuous = false;
            }

            var cutoff = Math.Max(1, nowMs - RetentionMs);
            changed |= _intervals.RemoveAll(i => i.ToMs <= cutoff) > 0;
            if (_manual.RemoveAll(i => i.ToMs <= cutoff) > 0) _manualDirty = true;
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
            if (_manualDirty)
            {
                _version++;
                if (SaveIntervals(_manualPath, _manual))
                {
                    _manualDirty = false;
                    _manualWarning = null;
                }
                else _manualWarning = "手动归属记录清理未能保存，本次运行已排除无效时段。";
            }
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
        var observed = At(_intervals, from);
        if (observed is { } interval && interval.AccountKey == key && interval.ToMs >= to) return true;
        if (_manual.Count == 0 || HasConflict(_intervals, key, from, to) ||
            HasConflict(_manual, key, from, to)) return false;
        // Join only overlapping coverage (including a manually asserted bridge). A one-ms
        // unobserved gap remains unknown. Observations of any other account take precedence.
        long cursor = from;
        while (true)
        {
            var auto = At(_intervals, cursor);
            var asserted = At(_manual, cursor);
            long last = Math.Max(auto?.AccountKey == key ? auto.ToMs : -1,
                asserted?.AccountKey == key ? asserted.ToMs : -1);
            if (last >= to) return true;
            if (last <= cursor) return false;
            cursor = last;
        }
    }

    private static int FirstEndingAtOrAfter(List<Interval> list, long time)
    {
        int lo = 0, hi = list.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (list[mid].ToMs < time) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    private static Interval? At(List<Interval> list, long time)
    {
        var i = FirstEndingAtOrAfter(list, time);
        return i < list.Count && list[i].FromMs <= time ? list[i] : null;
    }

    private static bool HasConflict(List<Interval> list, string key, long from, long to)
    {
        for (int i = FirstEndingAtOrAfter(list, from); i < list.Count && list[i].FromMs <= to; i++)
            if (list[i].AccountKey != key) return true;
        return false;
    }

    /// <summary>Only history covered by observation or explicit, non-conflicting user confirmation.</summary>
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
        if (SaveIntervals(_path, _intervals)) { _warning = null; _dirty = false; }
        else _warning = "账号归属记录未能持久化，本次运行仍使用已观察的区间。";
    }

    private static bool SaveIntervals(string path, List<Interval> intervals)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options))
            {
                JsonSerializer.Serialize(stream, intervals);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception e) when (IsStorageError(e)) { return false; }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception e) when (IsStorageError(e)) { }
        }
    }
}
