using System.Text.Json;
using KoiDial.History;
using KoiDial.Pricing;

namespace KoiDial.Live;

internal sealed partial class SessionIndex
{
    // 同一连接已提交的日报不需要每次刷新都从 SQLite 反序列化。外部写入、回滚和清空会重新载入元数据。
    private DailyUsageSnapshot? _snapshot;
    internal DailyUsageSnapshot Snapshot =>
        _snapshot ??= JsonSerializer.Deserialize<DailyUsageSnapshot>(Get("snapshot")!)! with { IndexedToolCalls = ReadDailyTools() };

    internal void ClearHistory()
    {
        // WorkBuddy 现已纳入用量历史，兼容接口缓存的同一份用量也遵守清空和保留期限。
        Execute("""
            DELETE FROM events;
            DELETE FROM files;
            DELETE FROM dirty;
            DELETE FROM legacy;
            DELETE FROM matched;
            DELETE FROM daily;
            DELETE FROM daily_peaks;
            DELETE FROM daily_tools;
            """);
        Set("legacy_files", "[]");
        Set("imported_at", "0");
        Set("snapshot", JsonSerializer.Serialize(DailyUsageSnapshot.Empty()));
        ReloadMetadata();
    }

    internal bool ApplyRetention(int retentionDays, long now)
    {
        var cutoff = DailyUsageRetention.CutoffDay(retentionDays, now) is { } date
            ? DailyUsageTime.FormatDay(date) : "";
        if (cutoff == _cutoff) return false;
        if (string.CompareOrdinal(cutoff, _cutoff) < 0)
        {
            // 放宽期限，仍存在的文件下次打开时才重建。已删除文件剩余的有效贡献继续保留。
            _checkpoints = null;
            Execute("DELETE FROM files");
        }
        else
        {
            Execute("""
                DELETE FROM events WHERE day<$0;
                DELETE FROM daily WHERE day<$0;
                DELETE FROM daily_peaks WHERE day<$0;
                DELETE FROM daily_tools WHERE day<$0;
                DELETE FROM dirty WHERE day<$0;
                DELETE FROM matched WHERE day<$0;
                DELETE FROM legacy WHERE day<$0;
                """, cutoff);
        }
        Set("cutoff", cutoff);
        _cutoff = cutoff;
        return true;
    }

    internal DailyUsageRefreshResult Summarize(IReadOnlyList<HistoryFileCursor> files, int candidates,
        long malformed, PriceTable prices, int retention, long now, bool force, CancellationToken ct)
    {
        var previous = Snapshot;
        var pricingRevision = $"2:{prices.Version}:{prices.Updated}";
        if (Get("price_revision") != pricingRevision || Get("peak_revision") != "2")
        {
            Execute("INSERT OR IGNORE INTO dirty SELECT DISTINCT day FROM events WHERE kind=0");
            Set("price_revision", pricingRevision);
            Set("peak_revision", "2");
            force = true;
        }
        var changedDays = Strings("SELECT day FROM dirty").ToArray();
        if (!force && changedDays.Length == 0 && previous.RetentionDays == retention
            && previous.Files.SequenceEqual(files) && candidates == files.Count)
            return new DailyUsageRefreshResult(false, 0, 0, previous);

        foreach (var day in changedDays)
        {
            ct.ThrowIfCancellationRequested();
            // 第一份已成功提交的响应拥有 key。文件消失时仍参与日报，重写时由其它副本接替。
            var responses = Strings("""
                    SELECT e.data FROM events e WHERE e.day=$0 AND e.kind=0 AND NOT EXISTS
                    (SELECT 1 FROM events other WHERE other.kind=0 AND other.id=e.id AND other.rowid<e.rowid)
                    """, day).Select(s => JsonSerializer.Deserialize<LiveResponse>(s)!).ToArray();
            var current = DailyUsageAggregator.Aggregate(responses, prices);
            if (DailyUsageTime.TryParseDay(day, out var date))
            {
                SummarizeTools(day, date);
                var peaks = HistoryPeakSpeedReader.ComputeDaily(responses, date, date);
                if (peaks.Count == 0) Execute("DELETE FROM daily_peaks WHERE day=$0", day);
                else Execute("INSERT OR REPLACE INTO daily_peaks VALUES($0,$1)", day, JsonSerializer.Serialize(peaks));
            }

            if (Scalar("SELECT rows_json FROM legacy WHERE day=$0", day) is string json)
            {
                var legacy = JsonSerializer.Deserialize<DailyUsageRow[]>(json)!;
                var matched = DailyUsageAggregator.Aggregate(
                    Strings("SELECT data FROM matched WHERE day=$0", day)
                        .Select(s => JsonSerializer.Deserialize<LiveResponse>(s)!), prices);
                // 已精确还原的日期无需永久保留一整套迁移对照表。
                if (legacy.SequenceEqual(matched))
                    Execute("DELETE FROM legacy WHERE day=$0; DELETE FROM matched WHERE day=$0", day);
                else
                    current = ReconcileMigration(current, legacy, matched);
            }

            if (current.Count == 0) Execute("DELETE FROM daily WHERE day=$0", day);
            else Execute("INSERT OR REPLACE INTO daily VALUES($0,$1)", day, JsonSerializer.Serialize(current));
        }

        Execute("DELETE FROM dirty");
        var rows = Strings("SELECT rows_json FROM daily ORDER BY day")
            .SelectMany(json => JsonSerializer.Deserialize<DailyUsageRow[]>(json)!).ToArray();
        var snapshot = new DailyUsageSnapshot(DailyUsageStore.SchemaVersion, now, retention, rows, files)
            { IndexedToolCalls = ReadDailyTools() };
        Set("snapshot", JsonSerializer.Serialize(snapshot));
        _snapshot = snapshot;
        return new DailyUsageRefreshResult(true, candidates, malformed, snapshot);
    }

    private IReadOnlyList<DailyToolUsage> ReadDailyTools() =>
        Strings("SELECT rows_json FROM daily_tools ORDER BY day")
            .SelectMany(json => JsonSerializer.Deserialize<DailyToolUsage[]>(json)!).ToArray();

    private void SummarizeTools(string day, DateOnly date)
    {
        // 请求和完成事件共用调用 ID。归档、复制的文件沿用与模型请求相同的首次入库规则。
        var counts = new List<(ToolData Tool, long Calls)>();
        using (var command = Command("""
            SELECT e.data, count(*) FROM events e WHERE e.kind=3 AND e.day=$0 AND NOT EXISTS
                (SELECT 1 FROM events other WHERE other.kind=3 AND other.id=e.id AND other.rowid<e.rowid)
            GROUP BY e.data
            """, day))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                counts.Add((JsonSerializer.Deserialize<ToolData>(reader.GetString(0))!, reader.GetInt64(1)));

        if (counts.Count == 0)
        {
            Execute("DELETE FROM daily_tools WHERE day=$0", day);
            return;
        }
        var rows = counts.GroupBy(c => (c.Tool.SourceId, c.Tool.Kind, c.Tool.Name))
            .Select(g => new DailyToolUsage(date, g.Key.SourceId, g.Key.Kind, g.Key.Name,
                g.Sum(c => c.Calls), g.Where(c => c.Tool.IsSubagent).Sum(c => c.Calls)));
        Execute("INSERT OR REPLACE INTO daily_tools VALUES($0,$1)", day, JsonSerializer.Serialize(rows));
    }

    internal IReadOnlyList<HistoryPeakSpeedSample> ReadDailyPeakSamples() =>
        Strings("SELECT rows_json FROM daily_peaks ORDER BY day")
            .SelectMany(json => JsonSerializer.Deserialize<HistoryPeakSpeedSample[]>(json)!).ToArray();

    // v1 只有日报，没有原始请求键。保留旧表中无法从旧文件前缀还原的部分，
    // 而新请求始终独立累加。没有任何原始日志也能完整保留那一天。
    private static IReadOnlyList<DailyUsageRow> ReconcileMigration(IReadOnlyList<DailyUsageRow> current,
        IReadOnlyList<DailyUsageRow> legacy, IReadOnlyList<DailyUsageRow> matched)
    {
        var rows = current.ToDictionary(r => (r.SourceId, r.Model, r.ProviderId));
        foreach (var old in legacy)
        {
            var key = (old.SourceId, old.Model, old.ProviderId);
            var covered = matched.Where(r => r.SourceId == old.SourceId && r.Model == old.Model &&
                (old.ProviderId is null || r.ProviderId == old.ProviderId)).ToArray();
            rows.TryGetValue(key, out var c);
            if (covered.Sum(r => r.Requests) >= old.Requests) continue;
            long Sum(long stored, Func<DailyUsageRow,long> get) =>
                Math.Max(0, stored - covered.Sum(get)) + (c is null ? 0 : get(c));
            rows[key] = old with
            {
                Requests = Sum(old.Requests, r => r.Requests),
                InputTokens = Sum(old.InputTokens, r => r.InputTokens),
                CachedInputTokens = Sum(old.CachedInputTokens, r => r.CachedInputTokens),
                CacheWriteInputTokens = Sum(old.CacheWriteInputTokens, r => r.CacheWriteInputTokens),
                OutputTokens = Sum(old.OutputTokens, r => r.OutputTokens),
                ReasoningTokens = Sum(old.ReasoningTokens, r => r.ReasoningTokens),
                MeasuredOutputTokens = Sum(old.MeasuredOutputTokens, r => r.MeasuredOutputTokens),
                MeasuredMs = Sum(old.MeasuredMs, r => r.MeasuredMs),
                CostMicroUsd = Sum(old.CostMicroUsd, r => r.CostMicroUsd),
                UnpricedRequests = Sum(old.UnpricedRequests, r => r.UnpricedRequests)
            };
        }
        return rows.Values.OrderBy(r => r.SourceId, StringComparer.Ordinal)
            .ThenBy(r => r.Model, StringComparer.Ordinal).ThenBy(r => r.ProviderId, StringComparer.Ordinal).ToArray();
    }
}
