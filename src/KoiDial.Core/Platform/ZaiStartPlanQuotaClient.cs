using System.Globalization;
using System.Text.Json;

namespace KoiDial.Platform;

/// <summary>Z.ai / BigModel Start Plan 的一条一次性额度（接口里叫 balance bucket）。</summary>
public sealed record ZaiStartPlanQuotaBucket(
    string ModelName,
    string UnitType,
    double TotalUnits,
    double UsedUnits,
    double RemainingUnits,
    long? ExpiresAtUnixSeconds)
{
    public double UsedPercent => TotalUnits > 0
        ? Math.Clamp(UsedUnits / TotalUnits * 100d, 0d, 100d)
        : 0d;

    public double RemainingPercent => TotalUnits > 0
        ? Math.Clamp(RemainingUnits / TotalUnits * 100d, 0d, 100d)
        : 0d;
}

/// <summary>
/// Start Plan 的额度快照。Start Plan 走 ZCode 账号下的一次性 token 额度
/// （billing/balance），不是 GLM Coding Plan 的 5 小时 / 周 credits 窗口。
/// </summary>
public sealed record ZaiStartPlanQuotaSnapshot(
    string ProviderLabel,
    string? PlanName,
    IReadOnlyList<ZaiStartPlanQuotaBucket> Buckets,
    long CapturedAtUnixSeconds)
{
    public ZaiStartPlanQuotaSnapshot? ActiveAt(long now)
    {
        var active = Buckets.Where(b => b.ExpiresAtUnixSeconds is { } until ? until > now :
            CapturedAtUnixSeconds > 0 && CapturedAtUnixSeconds <= now && now - CapturedAtUnixSeconds < 86400).ToArray();
        return active.Length == 0 ? null : this with { Buckets = active };
    }
}

/// <summary>
/// 读取 ZCode 最近一次查询 Start Plan 额度时写进本机日志的 billing/balance 响应。
///
/// Start Plan 的余额接口使用 ZCode 的登录令牌，令牌以加密形式保存在 ZCode 自己的
/// 凭据文件里。为不改动或解密其它应用的登录凭据，这里只读 ZCode 已经写入本机日志的
/// 最近一次官方响应（日志目录 ~/.zcode/v2/logs）。ZCode 没有查询过时返回 null。
/// 数据只用于本机展示，不参与多设备同步。
/// </summary>
public sealed class ZaiStartPlanQuotaClient
{
    private const string BalanceLogMarker = "billing/balance 请求完成";
    private const string ZaiProviderId = "account:zai-start-plan";
    private const string BigModelProviderId = "account:bigmodel-start-plan";
    private const int MaxLogFilesToScan = 7;
    private readonly string _logDirectory;
    private readonly object _lock = new();
    private readonly Dictionary<string, (long Size, DateTime Stamp, ZaiStartPlanQuotaSnapshot[] Rows)> _cache = [];

    public ZaiStartPlanQuotaClient(string? userHome = null)
    {
        userHome ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _logDirectory = Path.Combine(userHome, ".zcode", "v2", "logs");
    }

    public string LogDirectory => _logDirectory;

    public ZaiStartPlanQuotaSnapshot? ReadLatest() => ReadLatestPerProvider().FirstOrDefault();

    /// <summary>每个区域独立取最后一次成功响应；空余额是有效结果，不能回退到旧套餐。</summary>
    public IReadOnlyList<ZaiStartPlanQuotaSnapshot> ReadLatestPerProvider()
    {
        lock (_lock) return ReadSnapshots();
    }

    private IReadOnlyList<ZaiStartPlanQuotaSnapshot> ReadSnapshots()
    {
        var found = new Dictionary<string, ZaiStartPlanQuotaSnapshot>(StringComparer.Ordinal);
        try
        {
            if (!Directory.Exists(_logDirectory)) return [];
            var files = Directory.GetFiles(_logDirectory, "*.log").OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
                .Take(MaxLogFilesToScan).ToArray();
            foreach (var old in _cache.Keys.Except(files).ToArray()) _cache.Remove(old);
            foreach (var file in files)
            {
                try
                {
                    var meta = new FileInfo(file);
                    var size = meta.Length;
                    var stamp = meta.LastWriteTimeUtc;
                    if (!_cache.TryGetValue(file, out var cached) || size != cached.Size || stamp != cached.Stamp)
                    {
                        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var reader = new StreamReader(stream);
                        var day = new Dictionary<string, ZaiStartPlanQuotaSnapshot>(StringComparer.Ordinal);
                        while (reader.ReadLine() is { } line)
                            if (TryParseLine(line, out var row) && row is not null) day[row.ProviderLabel] = row;
                        cached = _cache[file] = (size, stamp, day.Values.ToArray());
                    }
                    foreach (var row in cached.Rows) found.TryAdd(row.ProviderLabel, row);
                    if (found.Count == 2) break;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return found.Values.OrderByDescending(row => row.CapturedAtUnixSeconds).ToArray();
    }

    /// <summary>解析一行 ZCode 日志；不是 Start Plan 的余额记录时返回 false。</summary>
    internal static bool TryParseLine(string line, out ZaiStartPlanQuotaSnapshot? snapshot)
    {
        snapshot = null;
        var marker = line.IndexOf(BalanceLogMarker, StringComparison.Ordinal);
        if (marker < 0) return false;
        var json = line[(marker + BalanceLogMarker.Length)..].Trim();
        if (json.Length == 0 || json[0] != '{') return false;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            var providerId = ReadString(root, "providerId");
            if (providerId != ZaiProviderId && providerId != BigModelProviderId) return false;

            if (ReadNumber(root, "code") is not 0) return false;
            if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
                return false;
            if (ReadNumber(payload, "code") is not 0) return false;
            if (!payload.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return false;
            if (!data.TryGetProperty("balances", out var balances) || balances.ValueKind != JsonValueKind.Array)
                return false;

            var buckets = new List<ZaiStartPlanQuotaBucket>();
            foreach (var item in balances.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var total = ReadNumber(item, "total_units");
                var used = ReadNumber(item, "used_units");
                var remaining = ReadNumber(item, "remaining_units");
                if ((total.HasValue ? 1 : 0) + (used.HasValue ? 1 : 0) + (remaining.HasValue ? 1 : 0) < 2
                    || total < 0 || used < 0 || remaining < 0) continue;

                // 接口一般三个都给；缺一个时用另外两个补齐，避免显示成 0 或负数。
                total ??= (used ?? 0) + (remaining ?? 0);
                used ??= Math.Max(0, total.Value - (remaining ?? 0));
                remaining ??= Math.Max(0, total.Value - used.Value);

                if (!(total > 0)) continue;
                var name = ReadString(item, "show_name");
                if (string.IsNullOrWhiteSpace(name)) name = ReadFirstModelCapability(item);
                if (string.IsNullOrWhiteSpace(name)) name = "额度";

                var expires = ReadEpochSeconds(item, "expires_at") ?? ReadEpochSeconds(item, "period_end");
                buckets.Add(new ZaiStartPlanQuotaBucket(
                    name,
                    ReadString(item, "unit_type") ?? string.Empty,
                    total.Value,
                    used.Value,
                    remaining.Value,
                    expires));
            }

            // A successful empty balance snapshot supersedes old logs; never resurrect a previous grant.

            var capturedAt = ReadEpochSeconds(data, "server_time") ?? ReadLogTimestamp(line) ?? 0;
            snapshot = new ZaiStartPlanQuotaSnapshot(
                providerId == BigModelProviderId ? "BigModel" : "Z.ai",
                ReadActivePlanName(data),
                buckets,
                capturedAt);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ReadActivePlanName(JsonElement data)
    {
        if (!data.TryGetProperty("plans", out var plans) || plans.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var plan in plans.EnumerateArray())
        {
            if (plan.ValueKind != JsonValueKind.Object) continue;
            var status = ReadString(plan, "status");
            if (!string.Equals(status, "active", StringComparison.OrdinalIgnoreCase)) continue;
            var name = ReadString(plan, "name");
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }

        return null;
    }

    private static string? ReadFirstModelCapability(JsonElement item)
    {
        if (!item.TryGetProperty("capabilities", out var capabilities) ||
            capabilities.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var capability in capabilities.EnumerateArray())
        {
            if (capability.ValueKind != JsonValueKind.String) continue;
            var value = capability.GetString();
            if (value is not null && value.StartsWith("model:", StringComparison.OrdinalIgnoreCase))
                return value["model:".Length..].Trim();
        }

        return null;
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static double? ReadNumber(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)) return double.IsFinite(number) ? number : null;
        if (value.ValueKind == JsonValueKind.String &&
            double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            return double.IsFinite(number) ? number : null;
        return null;
    }

    private static long? ReadEpochSeconds(JsonElement element, string name)
    {
        var number = ReadNumber(element, name);
        if (number > 100_000_000_000) number /= 1000;
        return number is > 0 and <= 253402300799 ? (long)number.Value : null;
    }

    private static long? ReadLogTimestamp(string line)
    {
        // 行首形如 [2026-12-20 13:41:09.268]；server_time 缺失时用它兜底。
        if (line.Length < 24 || line[0] != '[') return null;
        var end = line.IndexOf(']');
        if (end <= 1) return null;
        return DateTime.TryParseExact(line[1..end], "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal, out var local)
            ? new DateTimeOffset(local).ToUnixTimeSeconds()
            : null;
    }
}
