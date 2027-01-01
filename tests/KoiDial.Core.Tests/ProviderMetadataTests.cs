using KoiDial.History;
using KoiDial.Live;
using KoiDial.Pricing;

namespace KoiDial.Core.Tests;

public sealed class ProviderMetadataTests
{
    [Fact]
    public async Task Explicit_route_and_fast_fields_survive_incremental_history_and_group_by_provider()
    {
        using var home = new LiveTestHome();
        var t = home.T0;
        var path = home.WriteCodex("sessions/provider.jsonl",
        [
            LiveTestHome.CodexEnvelope(t, "session_meta", new() { ["id"] = "provider", ["model_provider"] = " OpenAI " }),
            LiveTestHome.CodexEnvelope(t+100, "turn_context", new() { ["model"]="gpt-6.2-sol", ["service_tier"]="priority" }),
            LiveTestHome.CodexTaskStarted(t+200),
            LiveTestHome.CodexModernUsage(t+1000, "first", "provider", "gpt-6.2-sol", 1000, 0)
        ]);
        var store=Path.Combine(home.Root, DailyUsageStore.DefaultFileName);
        using (var reader = new HistoryLogReader(home.CodexHome, home.DshHome, false, home.Root))
        {
            var first = await new DailyUsageHistory(store, reader, nowMs:()=>home.Now).RefreshAsync(true,false,0);
            Assert.Equal("openai", Assert.Single(first.Rows).ProviderId);
            Assert.Equal(4000, Assert.Single(first.Rows).CostMicroUsd);
        }
        home.AppendLines(path,
        [
            LiveTestHome.CodexEnvelope(t+2000, "turn_context", new() { ["model"] = "gpt-6.2-sol", ["model_provider"] = "proxy-route", ["service_tier"]="default" }),
            LiveTestHome.CodexTaskStarted(t+2100),
            LiveTestHome.CodexModernUsage(t+3000, "second", "provider", "gpt-6.2-sol", 1000, 0)
        ], home.Now+1_000);
        using var resumed = new HistoryLogReader(home.CodexHome, home.DshHome, false, home.Root);
        var result=await new DailyUsageHistory(store, resumed, nowMs:()=>home.Now+1000).RefreshAsync(true,false,0);
        Assert.Equal(2,result.Rows.Count);
        var day=DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(t).LocalDateTime);
        var routes=UsageBreakdowns.Build(result.Rows,day,day,null,UsageBreakdownDimension.Provider);
        Assert.Equal(2,routes.Count);
        Assert.Equal(1,routes.Single(r=>r.Key=="openai").Totals.Requests);
        Assert.Equal(1,routes.Single(r=>r.Key=="proxy-route").Totals.Requests);
        Assert.Equal(2,Assert.Single(UsageBreakdowns.Build(result.Rows,day,day,null,UsageBreakdownDimension.Source)).Totals.Requests);
        var responses=await resumed.ReadAllAsync(true,false);
        Assert.True(responses.Responses.Single(r=>r.ProviderId=="openai").FastMode);
        Assert.False(responses.Responses.Single(r=>r.ProviderId=="proxy-route").FastMode);
    }

    [Fact]
    public void Price_and_provider_metadata_use_structured_fields_only()
    {
        Assert.Null(ProviderMetadata.Normalize("https://example.com/api"));
        Assert.Null(ProviderMetadata.Normalize("sk-example-secret"));
        Assert.Equal("openrouter",ProviderMetadata.Normalize("OpenRouter"));
        var response = new LiveResponse("k","claude","a",null,"claude-haiku-5-5",1_000,5_000,1000,0,1000,500,0,null,true)
        {ProviderId="anthropic",CacheWrite1hInputTokens=1000};
        var expected=PriceTable.Bundled.CostMicroUsd(response.Model,"anthropic",new PriceTokenCounts(1000,0,1000,1000,500,0),response.EndMs);
        Assert.NotNull(expected);
        Assert.Equal(expected,PriceTable.Bundled.CostMicroUsd(response));
        Assert.NotEqual(PriceTable.Bundled.CostMicroUsd(response with {CacheWrite1hInputTokens=0}), expected);
        var day = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(response.EndMs).LocalDateTime);
        var rows=DailyUsageAggregator.Aggregate([response with { ProviderId=null }]);
        Assert.Equal("未知供应商",Assert.Single(UsageBreakdowns.Build(rows,day,day,null,UsageBreakdownDimension.Provider)).Name);
    }

    [Fact]
    public async Task Full_history_scan_reports_parse_errors_and_data_mtime_by_source()
    {
        using var home = new LiveTestHome();
        home.WriteCodex("sessions/status.jsonl", [LiveTestHome.CodexMeta(home.T0,"status"),"{invalid-json",LiveTestHome.CodexModernUsage(home.T0+1000,"valid","status","gpt-6.2-sol",100,20)]);
        using var reader = new HistoryLogReader(home.CodexHome, home.DshHome, false, home.Root);
        var result=await new DailyUsageHistory(Path.Combine(home.Root,DailyUsageStore.DefaultFileName),reader,nowMs:()=>home.Now).RefreshAsync(true,true,0);
        var codex=reader.SourceDiagnostics.Single(x=>x.SourceId=="codex");
        Assert.Equal(1,codex.MalformedLines);
        Assert.Equal(home.Now,codex.LatestFileAtMs);
        Assert.Equal(home.Now,codex.CheckedAtMs);
        Assert.Equal(1,codex.FileCount);
        Assert.True(codex.HadHistory);
        Assert.Equal(0,reader.SourceDiagnostics.Single(x=>x.SourceId=="dsh").MalformedLines);
        Assert.NotNull(result.SourceWarning);
    }
}
