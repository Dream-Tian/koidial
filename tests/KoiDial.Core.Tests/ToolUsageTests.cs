using System.Text.Json;
using KoiDial.History;
using KoiDial.Live;
using Microsoft.Data.Sqlite;

namespace KoiDial.Core.Tests;

public sealed class ToolUsageTests : IDisposable
{
    private readonly LiveTestHome _home = new();
    private long T => _home.T0;
    private string Store => Path.Combine(_home.Root, DailyUsageStore.DefaultFileName);
    private HistoryLogReader Reader() => new(_home.CodexHome, _home.DshHome, userHome: _home.Root);
    private DailyUsageHistory History(HistoryLogReader reader) => new(Store, reader, nowMs: () => _home.Now);
    public void Dispose() => _home.Dispose();

    private static string Response(long ts, string name, string id, object? args = null, int ordinal = 10) =>
        LiveTestHome.CodexEnvelope(ts, "response_item", new()
        {
            ["type"] = "function_call", ["name"] = name, ["call_id"] = id, ["arguments"] = args
        }, ordinal);

    private static string Completed(long ts, object item) =>
        LiveTestHome.CodexEnvelope(ts, "event_msg", new() { ["type"] = "item_completed", ["item"] = item });

    [Fact]
    public async Task Codex_counts_calls_without_usage_and_deduplicates_mcp_requests_results_and_nested_items()
    {
        var path = _home.WriteCodex("sessions/main.jsonl", [
            LiveTestHome.CodexMeta(T, "main"),
            LiveTestHome.CodexEnvelope(T + 1, "response_item", new()
            {
                ["type"] = "function_call", ["namespace"] = "mcp__repo", ["name"] = "search",
                ["call_id"] = "private-call-id", ["arguments"] = "sensitive-argument"
            }),
            LiveTestHome.CodexToolCallOutput(T + 2, "function_call_output"),
            LiveTestHome.CodexEnvelope(T + 3, "response_item", new()
            {
                ["type"] = "custom_tool_call", ["name"] = "exec", ["call_id"] = "wrapper",
                ["input"] = "tools.mcp__never__called()"
            }),
            Completed(T + 4, new { type = "McpToolCall", id = "nested", server = "repo", tool = "search", status = "failed" }),
            Response(T + 5, "spawn_agent", "spawn", """{"agent_type":"explorer","message":"sensitive-argument"}"""),
            Response(T + 6, "wait_agent", "wait"),
            Completed(T + 7, new { type = "CollabAgentToolCall", id = "spawn", tool = "spawnAgent" }),
            Response(T + 8, "Skill", "skill", new { skill = "pdf" }),
            Completed(T + 9, new { type = "CommandExecution", id = "read",
                parsed_cmd = new[] { new { type = "unknown", cmd = "cat '/private-path/skills/report/SKILL.md'" } } }),
            Response(T + 10, "exec_command", "plain", new { cmd = "echo /private-path/skills/not-a-skill/SKILL.md" }),
            LiveTestHome.CodexMessage(T + 11, "user")
        ]);
        using (var reader = Reader())
        {
            var history = History(reader);
            var result = await history.RefreshAsync(true, false, 0);
            Assert.Empty(result.Rows);
            var rows = result.Snapshot.ToolCalls;
            Assert.Equal(7, rows.Sum(r => r.Calls));
            Assert.Equal(2, rows.Single(r => r.Kind == ToolCallKind.Mcp && r.Name == "repo.search").Calls);
            Assert.Equal("explorer", rows.Single(r => r.Kind == ToolCallKind.Subagent).Name);
            Assert.Equal("pdf", rows.Single(r => r.Kind == ToolCallKind.Skill).Name);
            Assert.Equal("report", rows.Single(r => r.Kind == ToolCallKind.SkillRead).Name);
            Assert.All(rows, r => Assert.Equal(0, r.SubagentCalls));
            Assert.DoesNotContain("repo.search", File.ReadAllText(Store));
            using var db = new SqliteConnection($"Data Source={history.IndexPath};Pooling=False");
            db.Open();
            using var query = db.CreateCommand();
            query.CommandText = "SELECT group_concat(id || data) FROM events WHERE kind=3";
            var data = Assert.IsType<string>(query.ExecuteScalar());
            Assert.DoesNotContain("sensitive-argument", data);
            Assert.DoesNotContain("private-call-id", data);
            Assert.DoesNotContain("private-path", data);
        }

        using var restarted = Reader();
        var saved = History(restarted);
        var same = await saved.RefreshAsync(true, false, 0);
        Assert.False(same.ScannedLogs);
        Assert.Equal(7, same.Snapshot.ToolCalls.Sum(r => r.Calls));
        _home.AppendLines(path, [
            Completed(T + 86_400_000, new { type = "McpToolCall", id = "private-call-id", server = "repo", tool = "search" }),
            Response(T + 86_400_001, "mcp__repo__search", "tomorrow")
        ], _home.Now + 1000);
        await restarted.ReadLiveAsync(_home.Now, true, false);
        Assert.Equal(1, restarted.LastRead.ResumedFiles);
        var days = (await saved.RefreshAsync(true, false, 0)).Snapshot.ToolCalls;
        Assert.Equal(0, restarted.LastRead.ContentBytes);
        Assert.Equal(1, days.Single(r => r.Day == DailyUsageTime.LocalToday(T).AddDays(1)).Calls);
        Assert.Equal(3, ToolUsage.Breakdown(days).First().Calls);
    }

    [Fact]
    public async Task Subagent_uses_own_calls_only_and_moved_archives_do_not_inflate_counts()
    {
        var lines = new[]
        {
            LiveTestHome.CodexMeta(T, "child", sourceSubagent: true, startOrdinal: 7),
            Response(T - 5000, "mcp__copied__old", "old"),
            Response(T + 1, "mcp__copied__inherited", "inherited", ordinal: 5),
            Response(T + 2, "mcp__repo__search", "child-call")
        };
        var path = _home.WriteCodex("sessions/child.jsonl", lines);
        _home.WriteCodex("sessions/main.jsonl", [
            Response(T, "spawn_agent", "spawn"), Response(T, "mcp__repo__search", "main-call"),
            LiveTestHome.CodexModernUsage(T + 1, "response", "main", "model", 42, 12)
        ]);
        using var reader = Reader();
        var history = History(reader);
        await history.RefreshAsync(true, false, 0);
        File.Delete(path);
        _home.WriteCodex("archived_sessions/child.jsonl", lines);
        var result = await history.RefreshAsync(true, false, 0);
        var response = Assert.Single(result.Rows);
        Assert.Equal(1, response.Requests);
        Assert.Equal(12, response.OutputTokens);
        Assert.Equal(3, result.Snapshot.ToolCalls.Sum(r => r.Calls));
        var mcp = result.Snapshot.ToolCalls.Single(r => r.Kind == ToolCallKind.Mcp);
        Assert.Equal(2, mcp.Calls);
        Assert.Equal(1, mcp.SubagentCalls);
        Assert.Contains(",codex,Mcp,repo.search,2,1", ToolUsage.Csv([mcp]));
        Assert.Empty((await history.ClearAsync()).ToolCalls);
        Assert.Equal(3, (await history.RefreshAsync(true, false, 0)).Snapshot.ToolCalls.Sum(r => r.Calls));
    }

    [Fact]
    public async Task Replayed_blocks_merge_by_id_independently_of_request_and_source()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_home.Root, ".claude/projects/demo")).FullName;
        object Block(string id, string name, object input) => new { type = "tool_use", id, name, input };
        string Assistant(object[] content) => JsonSerializer.Serialize(new
        {
            type = "assistant", timestamp = LiveTestHome.Iso(T), sessionId = "session",
            message = new { id = "msg", content, usage = new { output_tokens = 10 } }
        });
        var first = Block("one", "mcp__repo__search", new { });
        var second = Block("two", "Skill", new { skill = "demo:build", args = "private" });
        File.WriteAllLines(Path.Combine(dir, "session.jsonl"), [
            Assistant([first]), Assistant([first, second, Block("three", "Agent", new { subagent_type = "Explore" }),
                Block("four", "Task", new { }), Block("five", "Skill", new { skill = "/not/a/name" }),
                new { type = "text", text = "mcp__ignored" }, new { type = "tool_result", name = "Skill" }])
        ]);
        _home.WriteDsh("sessions/test/session.v4.jsonl", [
            LiveTestHome.DshHeader(T, "child", origin: "subagent"),
            LiveTestHome.DshEvent("assistant/message", T + 1, new()
            {
                ["message"] = new { id = "m", content = new[] { new { type = "tool-call", toolCallId = "one",
                    toolName = "mcp__repo__search" } } }
            })
        ]);
        using var reader = Reader();
        var result = await History(reader).RefreshAsync(["claude", "dsh"], 0);
        var calls = result.Snapshot.ToolCalls;
        Assert.Equal(6, calls.Sum(r => r.Calls));
        Assert.Equal(1, calls.Single(r => r.SourceId == "dsh").SubagentCalls);
        Assert.Equal(2, calls.Where(r => r.Kind == ToolCallKind.Mcp).Sum(r => r.Calls));
        Assert.Equal(2, calls.Where(r => r.Kind == ToolCallKind.Subagent).Sum(r => r.Calls));
        Assert.Contains(calls, r => r.Kind == ToolCallKind.Skill && r.Name == "demo:build");
        Assert.Contains(calls, r => r.Kind == ToolCallKind.Skill && r.Name == "Skill");
        Assert.Equal(10, Assert.Single(result.Rows).OutputTokens);
    }

    [Fact]
    public async Task Dsh_fork_is_a_launch_and_gemini_checkpoints_contribute_without_replaying_live_activity()
    {
        _home.WriteDsh("sessions/test/session.v4.jsonl", [
            LiveTestHome.DshHeader(T, "main"),
            LiveTestHome.DshEvent("assistant/message", T + 1, new()
            {
                ["message"] = new { id = "fork", content = new[]
                {
                    new { type = "tool-call", id = "f", name = "subagent_fork", arguments = """{"name":"private","prompt":"private"}""" },
                    new { type = "tool-call", id = "s", name = "skill", arguments = """{"name":"build"}""" },
                    new { type = "tool-call", id = "w", name = "wait_agent", arguments = "{}" }
                } }
            })
        ]);
        var dir = Directory.CreateDirectory(Path.Combine(_home.Root, ".gemini/tmp/demo/chats")).FullName;
        var checkpoint = LiveTestHome.Json(new()
        {
            ["$set"] = new { messages = new[]
            {
                new { id = "gemini-1", type = "gemini", timestamp = LiveTestHome.Iso(T), toolCalls = new[]
                    { new { id = "s", name = "activate_skill", args = new { name = "format" } } } }
            } }
        });
        var path = Path.Combine(dir, "session.jsonl");
        File.WriteAllLines(path, [checkpoint, checkpoint]);
        _home.SetMtime(path, _home.Now);
        using var reader = Reader();
        var result = await History(reader).RefreshAsync(["dsh", "gemini"], 0);
        var calls = result.Snapshot.ToolCalls;
        Assert.Equal(4, calls.Sum(r => r.Calls));
        Assert.Equal("subagent_fork", calls.Single(r => r.Kind == ToolCallKind.Subagent).Name);
        Assert.Equal("wait_agent", calls.Single(r => r.Kind == ToolCallKind.Other).Name);
        Assert.Equal("build", calls.Single(r => r.SourceId == "dsh" && r.Kind == ToolCallKind.Skill).Name);
        Assert.Equal("format", calls.Single(r => r.SourceId == "gemini").Name);
        Assert.DoesNotContain("private", ToolUsage.Csv(calls));
        Assert.Equal(LiveAgentPhase.Idle, Assert.Single((await reader.ReadLiveAsync(_home.Now, ["gemini"])).Agents).Phase);
    }

    [Fact]
    public async Task Retention_rewrite_and_upgrade_update_tool_only_days()
    {
        const string path = "sessions/test.jsonl";
        var lines = new[] { Response(T - 5 * 86_400_000, "Skill", "first"), Response(T, "Skill", "second") };
        _home.WriteCodex(path, lines);
        using (var reader = Reader())
        {
            var history = History(reader);
            Assert.Equal(2, (await history.RefreshAsync(true, false, 0)).Snapshot.ToolCalls.Count);
            Assert.Single((await history.RefreshAsync(true, false, 1)).Snapshot.ToolCalls);
            Assert.Equal(2, (await history.RefreshAsync(true, false, 0)).Snapshot.ToolCalls.Count);
            using var db = new SqliteConnection($"Data Source={history.IndexPath};Pooling=False");
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                DROP TABLE daily_tools;
                DELETE FROM events WHERE kind=3;
                UPDATE files SET checkpoint=json_set(checkpoint,'$.ParserRevision',1);
                """;
            cmd.ExecuteNonQuery();
        }
        using var restarted = Reader();
        var current = History(restarted);
        Assert.Equal(2, (await current.RefreshAsync(true, false, 0)).Snapshot.ToolCalls.Count);
        Assert.Equal(1, restarted.LastRead.RebuiltFiles);
        Assert.False((await current.RefreshAsync(true, false, 0)).ScannedLogs);
        _home.WriteCodex(path, [Response(T, "agent", "new")], _home.Now + 500);
        var corrected = await current.RefreshAsync(true, false, 0);
        Assert.Equal(ToolCallKind.Subagent, Assert.Single(corrected.Snapshot.ToolCalls).Kind);
        File.Delete(_home.CodexFile(path));
        Assert.Single((await current.RefreshAsync(true, false, 0)).Snapshot.ToolCalls);
        Assert.Empty((await current.ClearAndRefreshAsync(true, false, 0)).Snapshot.ToolCalls);
    }
}
