using System.Text;
using KoiDial.Live;

namespace KoiDial.History;

/// <summary>SkillRead 是读取技能说明的线索，单列以免当成显式 Skill 调用。</summary>
public enum ToolCallKind { Mcp, Skill, SkillRead, Subagent, Other }

/// <summary>本地日、来源、分类和工具名对应的计数。SubagentCalls 是 Calls 中由子代理发起的部分。</summary>
public sealed record DailyToolUsage(DateOnly Day, string SourceId, ToolCallKind Kind, string Name,
    long Calls, long SubagentCalls);

public sealed record ToolUsageRow(string SourceId, ToolCallKind Kind, string Name, long Calls, long SubagentCalls);

public static class ToolUsage
{
    public static bool Supports(string sourceId) => sourceId is
        LiveSources.Codex or LiveSources.Claude or LiveSources.Qoder or LiveSources.Dsh
        or LiveSources.Gemini or LiveSources.Kimi or LiveSources.Grok
        or LiveSources.Pi or LiveSources.Omp or LiveSources.CommandCode
        or LiveSources.WorkBuddy or LiveSources.WorkBuddyAi or LiveSources.CodeBuddy;

    // 同一设备的同一分组只有一个累计值，重复行不相加。空数组表示已统计，旧设备缺失字段为 null。
    internal static IReadOnlyList<DailyToolUsage>? Normalize(IReadOnlyList<DailyToolUsage>? rows)
    {
        if (rows == null) return null;
        var unique = new Dictionary<(DateOnly, string, ToolCallKind, string), DailyToolUsage>();
        foreach (var row in rows)
        {
            if (row == null || row.Day == default || !Supports(row.SourceId) || !Enum.IsDefined(row.Kind)
                || row.Name is not { Length: > 0 and <= 321 }
                || !row.Name.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or ':')
                || row.Calls is <= 0 or > int.MaxValue || row.SubagentCalls < 0 || row.SubagentCalls > row.Calls)
                continue;

            var key = (row.Day, row.SourceId, row.Kind, row.Name);
            if (!unique.TryGetValue(key, out var prior) || row.Calls > prior.Calls
                || row.Calls == prior.Calls && row.SubagentCalls > prior.SubagentCalls)
                unique[key] = row;
        }
        return Array.AsReadOnly(unique.Values.OrderBy(r => r.Day).ThenBy(r => r.SourceId, StringComparer.Ordinal)
            .ThenBy(r => r.Kind).ThenBy(r => r.Name, StringComparer.Ordinal).ToArray());
    }

    /// <summary>设备已由同步目录按 ID 选出最新快照。这里只合并不同设备的同日统计，供界面和 CSV 共用。</summary>
    public static IReadOnlyList<DailyToolUsage> Merge(IEnumerable<UsageSyncSnapshot> devices) =>
        devices.SelectMany(d => d.ToolCalls ?? [])
            .GroupBy(r => (r.Day, r.SourceId, r.Kind, r.Name))
            .Select(g => new DailyToolUsage(g.Key.Day, g.Key.SourceId, g.Key.Kind, g.Key.Name,
                g.Sum(r => r.Calls), g.Sum(r => r.SubagentCalls)))
            .OrderBy(r => r.Day).ToArray();

    public static IReadOnlyList<ToolUsageRow> Breakdown(IEnumerable<DailyToolUsage> rows) =>
        rows.GroupBy(r => (r.SourceId, r.Kind, r.Name))
            .Select(g => new ToolUsageRow(g.Key.SourceId, g.Key.Kind, g.Key.Name,
                g.Sum(r => r.Calls), g.Sum(r => r.SubagentCalls)))
            .OrderByDescending(r => r.Calls).ThenBy(r => r.Kind)
            .ThenBy(r => r.Name, StringComparer.Ordinal).ThenBy(r => r.SourceId, StringComparer.Ordinal)
            .ToArray();

    public static string Csv(IEnumerable<DailyToolUsage> rows)
    {
        var csv = new StringBuilder().AppendLine("date,source,kind,name,calls,subagent_calls");
        foreach (var row in rows.OrderBy(r => r.Day).ThenBy(r => r.SourceId, StringComparer.Ordinal)
                     .ThenBy(r => r.Kind).ThenBy(r => r.Name, StringComparer.Ordinal))
        {
            csv.Append(DailyUsageTime.FormatDay(row.Day)).Append(',').Append(DailyUsageCsv.Escape(row.SourceId))
                .Append(',').Append(row.Kind).Append(',').Append(DailyUsageCsv.Escape(row.Name))
                .Append(',').Append(row.Calls).Append(',').Append(row.SubagentCalls).AppendLine();
        }
        return csv.ToString();
    }
}
