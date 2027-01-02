using System.Text.Json;
using KoiDial.History;

namespace KoiDial.Live;

/// <summary>
/// 各解析器在过滤继承历史、合成消息等之后交入结构化调用。只向索引传递标识符和分类，
/// 不保存参数、命令、返回值或对话内容。一次调用可能没有对应的模型用量。
/// </summary>
internal sealed class ToolCallCollector(string file, Action<string, long, ToolCallKind, string, bool> emit)
{
    private long _line;
    private int _index;

    public void BeginLine(long number)
    {
        _line = number;
        _index = 0;
    }

    private void Add(string? id, long ts, ToolCallKind kind, string name, bool child) =>
        emit(id ?? $"line:{file}:{_line}:{_index++}", ts, kind, name, child);

    // 只允许短工具标识符。尤其不能把任意路径、命令行、用户任务标题当作工具名。
    private static string? Identifier(string? value) =>
        value is { Length: > 0 and <= 160 } && value.All(c =>
            char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or ':') ? value : null;

    private static string? Id(JsonElement item) => LiveJson.String(item, "call_id")
        ?? LiveJson.String(item, "callId") ?? LiveJson.String(item, "toolCallId") ?? LiveJson.String(item, "id");

    public void Blocks(JsonElement message, long ts, bool child, string? messageId)
    {
        if (!LiveJson.TryArray(message, "content", out var blocks)) return;
        var position = 0;
        foreach (var block in blocks.EnumerateArray())
        {
            position++;
            if (LiveJson.String(block, "type") is "tool_use" or "tool-call" or "toolCall")
                Call(block, ts, child, fallback: messageId == null ? null : $"block:{messageId}:{position}");
        }
    }

    public void Call(JsonElement item, long ts, bool child, string? name = null, string? fallback = null)
    {
        var id = Id(item) ?? fallback;
        var tool = Identifier(name ?? LiveJson.String(item, "name") ?? LiveJson.String(item, "toolName")
            ?? LiveJson.String(item, "tool") ?? LiveJson.NestedString(item, "function", "name"));
        var ns = Identifier(LiveJson.String(item, "namespace"));
        var server = Identifier(LiveJson.String(item, "server") ?? LiveJson.String(item, "server_name")
            ?? LiveJson.String(item, "serverName") ?? LiveJson.String(item, "server_label"));
        if (ns?.StartsWith("mcp__", StringComparison.Ordinal) == true) server = ns[5..];
        if (tool == null && id == null) return;
        tool ??= "未命名工具";
        if (tool.Length > 5 && tool.StartsWith("mcp__", StringComparison.Ordinal))
        {
            Add(id, ts, ToolCallKind.Mcp, tool[5..].Replace("__", "."), child);
            return;
        }
        if (!string.IsNullOrEmpty(server))
        {
            Add(id, ts, ToolCallKind.Mcp, server + "." + tool, child);
            return;
        }

        if (LiveJson.String(item, "type") is "McpToolCall" or "mcp_tool_call")
        {
            Add(id, ts, ToolCallKind.Mcp, tool, child);
            return;
        }

        switch (tool.ToLowerInvariant())
        {
            case "skill" or "use_skill" or "load_skill" or "activate_skill" or "skills.read" or "invoke_skill":
                Add(id, ts, ToolCallKind.Skill, Argument(item, "skill", "name", "skill_name") ?? tool, child);
                break;
            case "spawn_agent" or "spawnagent" or "task" or "agent" or "subagent" or "subagent_fork" or "delegate_to_agent":
                Add(id, ts, ToolCallKind.Subagent, Argument(item, "subagent_type", "agent_type", "agentType") ?? tool, child);
                break;
            case "read" or "read_file" or "exec_command" or "shell" or "shell_command" or "bash":
                var skill = ReadSkill(item);
                Add(id, ts, skill == null ? ToolCallKind.Other : ToolCallKind.SkillRead, skill ?? tool, child);
                break;
            default:
                Add(id, ts, ToolCallKind.Other, tool, child);
                break;
        }
    }

    private static string? Argument(JsonElement item, params string[] keys) =>
        WithArguments(item, args =>
        {
            foreach (var key in keys)
                if (Identifier(LiveJson.String(args, key)) is { } value) return value;
            return null;
        });

    private static string? WithArguments(JsonElement item, Func<JsonElement, string?> read)
    {
        if (!item.TryGetProperty("arguments", out var args) && !item.TryGetProperty("input", out args)
            && !item.TryGetProperty("args", out args)
            && !(LiveJson.TryObject(item, "function", out var function) && function.TryGetProperty("arguments", out args)))
            return null;
        if (args.ValueKind == JsonValueKind.Object) return read(args);
        if (args.ValueKind != JsonValueKind.String || args.GetString() is not { Length: > 0 and <= 65536 } json)
            return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object ? read(document.RootElement) : null;
        }
        catch (JsonException) { return null; }
    }

    private static string? ReadSkill(JsonElement item)
    {
        if (LiveJson.TryArray(item, "parsed_cmd", out var commands))
        {
            foreach (var command in commands.EnumerateArray())
            {
                if (LiveJson.String(command, "type") == "read"
                    && SkillPath(LiveJson.String(command, "path")) is { } path) return path;
                if (SkillCommand(LiveJson.String(command, "cmd")) is { } name) return name;
            }
            return null;
        }
        return WithArguments(item, args => SkillPath(LiveJson.String(args, "file_path") ?? LiveJson.String(args, "path"))
            ?? SkillCommand(LiveJson.String(args, "cmd") ?? LiveJson.String(args, "command")));
    }

    // 只认直接读取技能目录中说明文件的命令，忽略搜索、输出和脚本中出现的同名字符串。
    private static string? SkillCommand(string? command)
    {
        if (command == null || !command.StartsWith("cat ", StringComparison.Ordinal)) return null;
        var path = command[4..].TrimStart();
        if (path.StartsWith("-- ", StringComparison.Ordinal)) path = path[3..].TrimStart();
        int end = path.IndexOfAny([';', '|', '&', '\r', '\n']);
        return SkillPath((end < 0 ? path : path[..end]).Trim().Trim('"', '\''));
    }

    private static string? SkillPath(string? path)
    {
        if (path == null || !path.EndsWith("SKILL.md", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = path.Replace('\\', '/').Split('/');
        return parts.Length >= 3 && parts[^1].Equals("SKILL.md", StringComparison.OrdinalIgnoreCase)
            && parts.Contains("skills", StringComparer.OrdinalIgnoreCase) ? Identifier(parts[^2]) : null;
    }

    public void CodexResponse(JsonElement item, long time, bool child)
    {
        var type = LiveJson.String(item, "type");
        if (type is "function_call" or "custom_tool_call" or "mcp_tool_call")
        {
            // Code mode 的 exec 是容器。其内部工具由各自的 item_completed 记录，不能执行或解析 JS 猜次数。
            if (type == "custom_tool_call" && LiveJson.String(item, "name") == "exec") return;
            Call(item, time, child);
        }
        else if (type is "web_search_call" or "image_generation_call" or "local_shell_call" or "computer_call")
            Call(item, time, child, type[..^5]);
    }

    public void CodexEvent(JsonElement payload, long time, bool child)
    {
        var type = LiveJson.String(payload, "type");
        if (type is "mcp_tool_call_begin" or "mcp_tool_call_end")
        {
            if (LiveJson.TryObject(payload, "invocation", out var invocation) && Id(payload) is { } id)
                Call(invocation, time, child, fallback: id);
            return;
        }
        if (type is "collab_agent_spawn_begin" or "collab_agent_spawn_end")
        {
            if (Id(payload) != null) Call(payload, time, child, "spawn_agent");
            return;
        }
        if (type != "item_completed" || !LiveJson.TryObject(payload, "item", out var item) || Id(item) == null) return;
        var name = LiveJson.String(item, "type") switch
        {
            "McpToolCall" or "mcp_tool_call" => LiveJson.String(item, "tool") ?? LiveJson.String(item, "name"),
            "CollabAgentToolCall" or "collab_agent_tool_call" => LiveJson.String(item, "tool"),
            "CommandExecution" => "exec_command",
            "FileChange" => "apply_patch",
            "ImageView" => "view_image",
            "Extension" when LiveJson.String(item, "kind") == "web.search" => "web_search",
            _ => null
        };
        if (name != null) Call(item, time, child, name);
    }
}
