using System.Text.Json;
using KoiDial.History;

namespace KoiDial.Core.Tests;

public sealed class ToolUsageSyncTests : IDisposable
{
    private readonly LiveTestHome _home = new();
    private readonly string _local = Guid.NewGuid().ToString("N");
    private readonly string _remote = Guid.NewGuid().ToString("N");
    private static readonly DailyUsageRow Row = new("2026-12-31", "codex", "model", 1, 100, 5, 0, 20, 0, 20, 1000, 0, 0);
    private static readonly DailyToolUsage Mcp = new(new(2026, 12, 31), "codex", ToolCallKind.Mcp, "repo.search", 6, 2);
    private static readonly DailyToolUsage Skill = new(Mcp.Day.AddDays(-1), "claude", ToolCallKind.Skill, "pdf", 2, 1);
    private static readonly UsageSyncQuota Quota = new("account", [new(1000, "model", 10, 0, 0, 20, 0)], []);
    private string FilePath(string kind) => Path.Combine(_home.Root, kind, $"device-{_local}.json");
    public void Dispose() => _home.Dispose();

    [Fact]
    public void Tool_counts_use_their_own_snapshot_and_follow_device_publication_and_removal()
    {
        var folder = new UsageSyncFolder(_home.Root);
        var tools = new[] { Mcp, Skill };
        var first = folder.PublishAndRead(_local, "A", [Row], 480, 1000, quota: Quota, toolCalls: tools);
        var daily = File.ReadAllText(FilePath("devices"));
        Assert.Contains("\"tools_separate\":true", daily);
        Assert.DoesNotContain("repo.search", daily);
        Assert.DoesNotContain("repo.search", File.ReadAllText(FilePath("quota")));
        var toolJson = File.ReadAllText(FilePath("tools"));
        Assert.DoesNotContain("account", toolJson);
        Assert.DoesNotContain("model", toolJson);
        using var parsed = JsonDocument.Parse(toolJson);
        var records = parsed.RootElement.GetProperty("tool_calls").EnumerateArray().ToArray();
        Assert.Equal(2, records.Length);
        Assert.Equal(new[] { "calls", "day", "kind", "name", "source_id", "subagent_calls" },
            records[0].EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("mcp", records[1].GetProperty("kind").GetString());
        Assert.Equal(new[] { Skill, Mcp }, Assert.Single(new UsageSyncFolder(_home.Root).Read().Devices).ToolCalls);

        Array.Reverse(tools);
        var same = folder.PublishAndRead(_local, "A", [Row], 480, 2000, quota: Quota, toolCalls: tools);
        Assert.False(same.Wrote);
        Assert.Same(first.Local.ToolCalls, same.Local.ToolCalls);
        tools[1] = Mcp with { Calls = 10 };
        Assert.Equal(6, folder.Read().Devices.Single().ToolCalls![1].Calls);
        var changed = folder.PublishAndRead(_local, "A", [Row], 480, 3000, quota: Quota, toolCalls: tools);
        Assert.True(changed.Wrote);
        Assert.Equal(first.Local.Revision + 1, changed.Local.Revision);
        Assert.Equal(10, changed.Local.ToolCalls![1].Calls);
        Assert.NotNull(changed.Local.Quota);
        Assert.False(folder.PublishAndRead(_local, "A", [Row], 480, 4000, quota: Quota).Wrote);
        var cleared = folder.PublishAndRead(_local, "A", [Row], 480, 5000, toolCalls: []);
        Assert.Empty(cleared.Local.ToolCalls!);
        Assert.Empty(cleared.Read.Warnings);
        Assert.Equal(1, folder.DeleteDevice(_local));
        Assert.False(File.Exists(FilePath("tools")));
    }

    [Fact]
    public void Duplicate_device_files_are_not_counted_twice_and_daily_csv_matches_the_selected_devices()
    {
        var folder = new UsageSyncFolder(_home.Root);
        folder.PublishAndRead(_local, "A", [], 0, 1000, toolCalls: [Mcp, Skill]);
        File.Copy(FilePath("devices"), Path.Combine(folder.DevicesPath, "conflict.json"));
        var b = new UsageSyncFolder(_home.Root);
        var old = b.PublishAndRead(_remote, "B", [Row], 0, 2000);
        Assert.Null(old.Local.ToolCalls);
        Assert.Empty(old.Read.Warnings);
        Assert.Equal(8, ToolUsage.Merge(old.Read.Devices).Sum(t => t.Calls));

        b.PublishAndRead(_remote, "B", [Row], 0, 3000, toolCalls:
            [Mcp with { Calls = 3, SubagentCalls = 1 }, Mcp with { SourceId = "claude" }]);
        var updated = folder.PublishAndRead(_local, "A", [], 0, 4000, toolCalls: [Mcp with { Calls = 7 }, Skill]);
        var devices = updated.Read.Devices;
        Assert.Equal(2, devices.Count);
        Assert.Empty(updated.Read.Warnings);
        var merged = ToolUsage.Merge(devices);
        Assert.Equal(3, merged.Count);
        var search = merged.Single(t => t.SourceId == "codex");
        Assert.Equal(10, search.Calls);
        Assert.Equal(3, search.SubagentCalls);
        Assert.Contains("2026-12-31,codex,Mcp,repo.search,10,3", ToolUsage.Csv(merged));
        Assert.Equal(9, ToolUsage.Merge(devices.Where(d => d.DeviceId == _remote)).Sum(t => t.Calls));
        Assert.Equal(9, updated.Local.ToolCalls!.Sum(r => r.Calls));
    }

    [Fact]
    public void Stale_missing_or_malformed_tool_files_do_not_remove_daily_rows_or_quota()
    {
        var folder = new UsageSyncFolder(_home.Root);
        folder.PublishAndRead(_local, "A", [Row], 0, 1000, quota: Quota, toolCalls: [Skill]);
        var path = FilePath("tools");
        var stale = File.ReadAllText(path);
        folder.PublishAndRead(_local, "A", [Row], 0, 2000, quota: Quota, toolCalls: [Mcp]);
        var fresh = File.ReadAllText(path);
        foreach (var content in new[] { stale, "{", fresh.Replace(_local, _remote),
                     fresh.Replace("\"updated_at_ms\":2000", "\"updated_at_ms\":1000"), null })
        {
            if (content == null) File.Delete(path);
            else File.WriteAllText(path, content);
            var result = folder.Read();
            var device = Assert.Single(result.Devices);
            Assert.Equal(Row, Assert.Single(device.Rows));
            Assert.NotNull(device.Quota);
            Assert.Null(device.ToolCalls);
            Assert.Contains("工具调用", Assert.Single(result.Warnings));
        }
        var recovered = folder.PublishAndRead(_local, "A", [Row], 0, 3000, quota: Quota, toolCalls: [Mcp]);
        Assert.True(recovered.Wrote);
        Assert.Equal(Mcp, Assert.Single(recovered.Local.ToolCalls!));
        Assert.Empty(recovered.Read.Warnings);
    }

    [Fact]
    public void Sync_validates_identifiers_counts_and_repeated_groups_before_writing()
    {
        var folder = new UsageSyncFolder(_home.Root);
        var result = folder.PublishAndRead(_local, "A", [], 0, 1000, toolCalls:
        [
            Mcp, Mcp, Mcp with { Calls = 2 }, Skill with { Name = "/private/raw/SKILL.md" },
            Skill with { Name = "echo secret" }, Skill with { Calls = long.MaxValue }, Skill with { SubagentCalls = 3 },
            Skill with { Kind = (ToolCallKind)99 }, Skill with { Day = default }, Skill with { SourceId = "unrecognized" }
        ]);
        Assert.Equal(Mcp, Assert.Single(result.Local.ToolCalls!));
        var json = File.ReadAllText(FilePath("tools"));
        Assert.DoesNotContain("private", json);
        Assert.DoesNotContain("secret", json);
    }

    [Fact]
    public void Oversized_tool_stats_do_not_block_other_snapshots_or_repeat_publication()
    {
        var folder = new UsageSyncFolder(_home.Root);
        var prefix = new string('x', 300);
        var large = Enumerable.Range(0, 45_000).Select(i => Mcp with { Name = prefix + i }).ToArray();
        var first = folder.PublishAndRead(_local, "A", [Row], 0, 1000, quota: Quota, toolCalls: large);
        Assert.True(first.Wrote);
        Assert.Null(first.PublishError);
        Assert.NotNull(first.Local.Quota);
        Assert.Null(first.Local.ToolCalls);
        Assert.Contains("工具调用", Assert.Single(first.Read.Warnings));
        Assert.False(folder.PublishAndRead(_local, "A", [Row], 0, 2000, quota: Quota, toolCalls: large).Wrote);
        var repaired = folder.PublishAndRead(_local, "A", [Row], 0, 3000, quota: Quota, toolCalls: [Mcp]);
        Assert.Empty(repaired.Read.Warnings);
        Assert.Equal(Mcp, Assert.Single(repaired.Local.ToolCalls!));
    }
}
