using System.Net;
using KoiDial.Platform;

namespace KoiDial.Core.Tests;

public class CodingPlanQuotaTests
{
    private static CodingPlanResult Parse(string id, string json) =>
        CodingPlanQuotaClient.Parse(CodingPlanProvider.All.Single(p => p.Id == id), json);

    [Fact] public void Glm_windows_recognize_credits_tokens_and_MCP_without_inventing_counts()
    {
        var view = Parse("glm-cn", """{"code":200,"success":true,"data":{"limits":[{"type":"CREDIT_LIMIT","unit":3,"number":5,"percentage":0,"nextResetTime":2000000000000},{"type":"TOKENS_LIMIT","unit":6,"percentage":"76.5"},{"type":"TIME_LIMIT","unit":5,"number":1,"percentage":100},{"type":"TOKENS_LIMIT","unit":3,"number":5},{"type":"unknown","percentage":25}]}}""");
        Assert.Equal(new[] {"5 小时","每周","MCP · 每月"}, view.Windows.Select(x => x.Label));
        Assert.Equal(new[] {0d,76.5,100d}, view.Windows.Select(x => x.UsedPercent));
        Assert.Equal(2_000_000_000L, view.Windows[0].ResetsAt);
    }

    [Fact] public void MiniMax_distinguishes_a_missing_window_from_zero_and_exhaustion()
    {
        var view = Parse("minimax-cn", """{"base_resp":{"status_code":0},"model_remains":[{"model_name":"general","current_interval_used_percent":"0%","current_interval_status":3,"current_weekly_used_percent":"100%","current_weekly_status":2,"weekly_end_time":2000000000000}]}""");
        var row = Assert.Single(view.Windows);
        Assert.Equal("每周", row.Label);
        Assert.Equal(100, row.UsedPercent);
        Assert.Empty(view.At(2_000_000_000).Windows);
        Assert.Single(view.At(1_999_999_999).Windows);
    }

    [Fact] public void Kimi_uses_counters_first_then_monthly_ratios()
    {
        var view = Parse("kimi-cn", """{"usage":{"limit":"100","remaining":"22","resetTime":"2031-01-01T00:00:00Z"},"limits":[{"window":{"duration":300,"timeUnit":"TIME_UNIT_MINUTE"},"detail":{"limit":100,"used":30}}],"usages":{"limit_5h":{"used_ratio":0},"limit7d":{"usedRatio":0},"limit_month_total":{"used_ratio":0.2},"limitMonthCode":{"usedRatio":0.125}}}""");
        Assert.Equal(new[] {30d,78d,20d,12.5d}, view.Windows.Select(x => x.UsedPercent));
        Assert.Equal(new[] {"5 小时","每周","月度总额","月度编程"}, view.Windows.Select(x => x.Label));
        Assert.NotNull(view.Windows[1].ResetsAt);
    }

    [Theory]
    [InlineData("glm-global","{\"code\":1309,\"data\":{\"limits\":[{\"type\":\"TOKENS_LIMIT\",\"percentage\":1}]}}")]
    [InlineData("minimax-global","{\"base_resp\":{\"status_code\":1016}}")]
    [InlineData("kimi-global","{\"usage\":{\"limit\":100},\"usages\":{\"limit5h\":{\"usedRatio\":\"NaN\"}}}")]
    [InlineData("glm-cn","{\"code\":200,\"data\":{\"limits\":[]}}")]
    public void Expired_unauthorized_and_missing_responses_do_not_show_a_card(string id,string json)
    {
        var v = Parse(id,json); Assert.Empty(v.Windows); Assert.NotNull(v.Notice);
    }

    [Theory]
    [InlineData("glm-cn","open.bigmodel.cn",false)]
    [InlineData("glm-global","api.z.ai",false)]
    [InlineData("minimax-cn","api.minimax.cn",true)]
    [InlineData("minimax-global","api.minimax.io",true)]
    [InlineData("kimi-cn","api.kimi.com",true)]
    [InlineData("kimi-global","api.kimi.ai",true)]
    public async Task Requests_only_target_fixed_regional_quota_endpoints(string id,string host,bool bearer)
    {
        var calls = 0;
        var api = new CodingPlanQuotaClient(_ => new HttpClient(new TestHandler(req =>
        {
            calls++;
            Assert.Equal("https", req.RequestUri!.Scheme); Assert.Equal(host, req.RequestUri.Host);
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal(bearer ? "Bearer test-key" : "test-key", req.Headers.GetValues("Authorization").Single());
            return new HttpResponseMessage(HttpStatusCode.Redirect) {
                Headers = { Location = new Uri("https://example.invalid/") }
            };
        })));
        var result = await api.ReadAsync(id,"test-key",null,CancellationToken.None);
        Assert.Equal(1,calls); Assert.Empty(result.Windows); Assert.DoesNotContain("test-key",result.Notice!);
    }

    [Fact]
    public async Task Explicit_GLM_expiry_is_not_confused_with_an_ordinary_rate_limit()
    {
        foreach (var (code, expired) in new[] { ("1309", true), ("1302", false) })
        {
            var api = new CodingPlanQuotaClient(_ => new HttpClient(new TestHandler(req =>
                new HttpResponseMessage(HttpStatusCode.TooManyRequests) {
                    Content = new StringContent("{\"error\":{\"code\":\"" + code + "\"}}")
                })));
            var result = await api.ReadAsync("glm-global","fixture",null,CancellationToken.None);
            Assert.Empty(result.Windows);
            Assert.Equal(expired,result.Notice!.Contains("已到期"));
        }
    }

    private sealed class TestHandler(Func<HttpRequestMessage,HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(send(r));
    }
}
