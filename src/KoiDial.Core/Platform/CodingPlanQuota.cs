using System.Globalization;
using System.Text.Json;

namespace KoiDial.Platform;

public enum QuotaApi { Glm, MiniMax, Kimi }

/// <summary>Only these provider/region pairs can receive a key; never follow or accept a custom endpoint.</summary>
public sealed record CodingPlanProvider(string Id, string Title, Uri Endpoint, QuotaApi Api)
{
    public override string ToString() => Title;
    public static readonly IReadOnlyList<CodingPlanProvider> All = Array.AsReadOnly<CodingPlanProvider>([
        new("glm-cn", "智谱 GLM Coding Plan", new("https://open.bigmodel.cn/api/monitor/usage/quota/limit"), QuotaApi.Glm),
        new("glm-global", "Z.ai GLM Coding Plan", new("https://api.z.ai/api/monitor/usage/quota/limit"), QuotaApi.Glm),
        new("minimax-cn", "MiniMax M Plan · 中国", new("https://api.minimax.cn/backend/account/token_plan/remains_percent"), QuotaApi.MiniMax),
        new("minimax-global", "MiniMax M Plan · 国际", new("https://api.minimax.io/backend/account/token_plan/remains_percent"), QuotaApi.MiniMax),
        new("kimi-cn", "Kimi Code · 中国", new("https://api.kimi.com/coding/v1/usages"), QuotaApi.Kimi),
        new("kimi-global", "Kimi Code · 国际", new("https://api.kimi.ai/coding/v1/usages"), QuotaApi.Kimi)
    ]);
}
public sealed record CodingPlanWindow(string Label, double UsedPercent, long? ResetsAt);
public sealed record CodingPlanResult(string Provider, IReadOnlyList<CodingPlanWindow> Windows, string? Notice = null,
    string? AccountId = null, string? AccountName = null, DateOnly? EndsOn = null, long? CheckedAtUnixSeconds = null)
{
    public string DisplayTitle => string.IsNullOrWhiteSpace(AccountName) ? Provider : $"{Provider} · {AccountName}";
    // A reset ends the observation's validity, NOT the subscription.
    public CodingPlanResult At(long now)
    {
        var valid = Windows.Where(x => x.ResetsAt is null || x.ResetsAt > now).ToArray();
        return this with { Windows = valid,
            Notice = valid.Length == 0 && Windows.Count > 0 && Notice is null && AccountId is not null
                ? "额度窗口已重置，等待刷新" : Notice };
    }
}

public sealed class CodingPlanQuotaClient
{
    private readonly Func<string?, HttpClient> _create;
    public CodingPlanQuotaClient() : this(proxy => OutboundNetwork.CreateClient(proxy, TimeSpan.FromSeconds(8), false)) { }
    internal CodingPlanQuotaClient(Func<string?, HttpClient> create) => _create = create;

    public async Task<CodingPlanResult> ReadAsync(string id, string key, string? proxy, CancellationToken ct)
    {
        var p = CodingPlanProvider.All.Single(p => p.Id == id);
        if (string.IsNullOrWhiteSpace(key) || key.Length > 2048 || key.Any(c => c < '!' || c > '~'))
            return new(p.Title, [], "请在设置中重新填写订阅 Key");
        try
        {
            using var client = _create(proxy);
            client.MaxResponseContentBufferSize = 256 * 1024;
            using var request = new HttpRequestMessage(HttpMethod.Get, p.Endpoint);
            request.Headers.TryAddWithoutValidation("Authorization", p.Api == QuotaApi.Glm ? key : "Bearer " + key);
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (p.Api == QuotaApi.Glm && (int)response.StatusCode == 429)
                {
                    // Z.ai error 1309 explicitly means the Coding Plan expired. Other rate-limit errors do not.
                    try
                    {
                        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                        if (GlmExpired(error.RootElement)) return new(p.Title, [], "供应商报告套餐已到期，请核对续订状态");
                    }
                    catch (JsonException) { }
                }
                return new(p.Title, [], (int)response.StatusCode is 401 or 403
                    ? "授权失败，请检查订阅 Key 和地区" : $"查询失败（HTTP {(int)response.StatusCode}）");
            }
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return Parse(p, body);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(p.Title, [], "查询超时"); }
        catch (HttpRequestException) { return new(p.Title, [], "暂时无法连接额度接口"); }
        catch (JsonException) { return new(p.Title, [], "无法识别额度响应"); }
    }

    internal static CodingPlanResult Parse(CodingPlanProvider p, string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var rows = new List<CodingPlanWindow>();
        if (root.ValueKind != JsonValueKind.Object)
            return new(p.Title, [], "无法识别额度响应");
        void Add(string label, double? percent, long? reset)
        {
            if (percent is not (>= 0 and <= 100) || rows.Count >= 32) return;
            rows.Add(new(label, percent.Value, reset));
        }

        switch (p.Api)
        {
            case QuotaApi.Glm:
                if (GlmExpired(root)) return new(p.Title, [], "供应商报告套餐已到期，请核对续订状态");
                if (Prop(root, "success").ValueKind == JsonValueKind.False || Number(root, "code") is not (null or 0 or 200))
                    return new(p.Title, [], "接口未授权或套餐不可用");
                foreach (var w in Items(Prop(root, "data"), "limits"))
                {
                    var type = Str(w, "type");
                    if (type is not ("TOKENS_LIMIT" or "CREDIT_LIMIT" or "TIME_LIMIT")) continue;
                    var unit = Number(w, "unit");
                    var number = Number(w, "number");
                    var period = (unit, number) switch {
                        (3, > 0) => $"{number:0} 小时", (6, _) => "每周", (5, 1) => "每月", _ => "套餐窗口" };
                    Add(type == "TIME_LIMIT" ? $"MCP · {period}" : period, Number(w, "percentage"), Epoch(w, "nextResetTime"));
                }
                break;
            case QuotaApi.MiniMax:
                if (Number(Prop(root, "base_resp"), "status_code") != 0)
                    return new(p.Title, [], "接口未授权或套餐不可用");
                foreach (var w in Items(root, "model_remains"))
                {
                    if (Str(w, "model_name") != "general") continue;
                    foreach (var (field, label, end) in new[] { ("interval", "5 小时", "end_time"), ("weekly", "每周", "weekly_end_time") })
                        if (Number(w, $"current_{field}_status") is 1 or 2)
                            Add(label, Number(w, $"current_{field}_used_percent"), Epoch(w, end));
                }
                break;
            case QuotaApi.Kimi:
                if (Prop(root, "error").ValueKind == JsonValueKind.Object)
                    return new(p.Title, [], "接口未授权或套餐不可用");
                void Count(string label, JsonElement obj)
                {
                    var limit = Number(obj, "limit");
                    if (limit is not > 0) return;
                    var used = Number(obj, "used") ?? (limit - Number(obj, "remaining"));
                    Add(label, used / limit * 100, Epoch(obj, "resetTime") ?? Epoch(obj, "reset_time"));
                }
                foreach (var w in Items(root, "limits"))
                {
                    var window = Prop(w, "window");
                    var period = (Number(window, "duration"), Str(window, "timeUnit")) switch {
                        (300, "TIME_UNIT_MINUTE") => "5 小时", (5, "TIME_UNIT_HOUR") => "5 小时",
                        (var n and > 0, "TIME_UNIT_MINUTE") => $"{n:0} 分钟", _ => "速率窗口" };
                    Count(period, Prop(w, "detail").ValueKind == JsonValueKind.Object ? Prop(w, "detail") : w);
                }
                Count("每周", Prop(root, "usage"));
                var ratios = Prop(root, "usages");
                foreach (var (key, alias, label) in new[] {
                    ("limit_5h", "limit5h", "5 小时"), ("limit_7d", "limit7d", "每周"),
                    ("limit_month_total", "limitMonthTotal", "月度总额"), ("limit_month_code", "limitMonthCode", "月度编程") })
                {
                    if (rows.Any(x => x.Label == label)) continue; // explicit counters before ratios
                    var obj = Prop(ratios, key);
                    if (obj.ValueKind != JsonValueKind.Object) obj = Prop(ratios, alias);
                    Add(label, (Number(obj, "used_ratio") ?? Number(obj, "usedRatio")) * 100,
                        Epoch(obj, "reset_time") ?? Epoch(obj, "resetTime"));
                }
                break;
        }
        return new(p.Title, rows, rows.Count == 0 ? "未返回可用套餐额度" : null);
    }

    private static bool GlmExpired(JsonElement root) => Number(root, "code") == 1309 ||
        Number(Prop(root, "error"), "code") == 1309;

    private static JsonElement Prop(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) ? v : default;
    private static IEnumerable<JsonElement> Items(JsonElement e, string n) =>
        Prop(e, n) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : [];
    private static string? Str(JsonElement e, string n) =>
        Prop(e, n) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    private static double? Number(JsonElement e, string n)
    {
        var v = Prop(e, n);
        double d;
        return ((v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out d)) ||
                (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString()?.Trim().TrimEnd('%'),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out d))) && double.IsFinite(d) ? d : null;
    }
    private static long? Epoch(JsonElement e, string n)
    {
        if (Number(e, n) is { } t)
        {
            if (t > 100_000_000_000) t /= 1000;
            return t is > 0 and <= 253402300799 ? (long)t : null;
        }
        return DateTimeOffset.TryParse(Str(e, n), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
            ? dt.ToUnixTimeSeconds() : null;
    }
}
