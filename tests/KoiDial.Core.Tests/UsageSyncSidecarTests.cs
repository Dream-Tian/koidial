using KoiDial.History;
using KoiDial.Live;
using System.Text.Json;

namespace KoiDial.Core.Tests;

public sealed class UsageSyncSidecarTests
{
    private static DailyUsageRow Row() => new("2026-12-31","codex","model",1,100,5,0,20,0,20,1000,0,0);
    private static UsageSyncQuota Quota(string model = "model") => new("fixture", [new(1000,model,10,0,0,20,0)], []) { AttributionVersion = 1 };

    [Fact]
    public void A_new_quota_is_separate_and_mismatch_does_not_reuse_prior_quota()
    {
        using var home = new LiveTestHome();
        var folder = new UsageSyncFolder(home.Root);
        var id = Guid.NewGuid().ToString("N");
        var first = folder.PublishAndRead(id,"fixture", [Row()],0,1000,quota:Quota());
        var dailyPath = Path.Combine(folder.DevicesPath,$"device-{id}.json");
        var quotaPath = Path.Combine(home.Root,"quota",$"device-{id}.json");
        Assert.True(File.Exists(quotaPath));
        Assert.Null(JsonSerializer.Deserialize<UsageSyncSnapshot>(File.ReadAllText(dailyPath))!.Quota);
        Assert.Equal(1,first.Local.Quota!.AttributionVersion);
        var previous = File.ReadAllText(quotaPath);
        folder.PublishAndRead(id,"fixture",[Row() with { Requests=2 }],0,2000,quota:Quota("new"));
        File.WriteAllText(quotaPath,previous);
        var read = folder.Read();
        Assert.Null(read.Devices.Single().Quota);
        Assert.Equal(2,read.Devices.Single().Rows.Single().Requests);
        Assert.Single(read.Warnings);
        folder.PublishAndRead(id,"fixture",[Row()],0,3000);
        Assert.Null(folder.Read().Devices.Single().Quota);
        Assert.False(File.Exists(quotaPath));
        folder.DeleteDevice(id);
        Assert.False(File.Exists(Path.Combine(home.Root,"heartbeats",$"device-{id}.json")));
    }

    [Fact]
    public void Oversize_quota_does_not_block_daily_usage()
    {
        using var home = new LiveTestHome();
        var folder = new UsageSyncFolder(home.Root);
        var id = Guid.NewGuid().ToString("N");
        folder.PublishAndRead(id,"fixture",[Row()],0,1000,quota:Quota());
        var next = folder.PublishAndRead(id,"fixture",[Row() with { Requests=2 }],0,2000,
            quota:Quota(new string('x',16*1024*1024)));
        Assert.Null(next.PublishError);
        Assert.Equal(2,next.Read.Devices.Single().Rows.Single().Requests);
        Assert.Null(next.Read.Devices.Single().Quota);
        Assert.Contains(next.Read.Warnings, w=>w.Contains("配额"));
    }

    [Fact]
    public void Idle_heartbeat_refreshes_without_rewriting_daily_snapshot()
    {
        using var home = new LiveTestHome();
        var folder=new UsageSyncFolder(home.Root);
        var id=Guid.NewGuid().ToString("N");
        var now=1_797_652_800_000;
        var first=folder.PublishAndRead(id,"fixture",[Row()],0,now);
        var later=now+25L*60*60*1000;
        var next=folder.PublishAndRead(id,"fixture",[Row()],0,later);
        Assert.False(next.Wrote);
        Assert.Equal(first.Local.Revision,next.Local.Revision);
        Assert.Equal(later,next.Read.Devices.Single().HeartbeatAtMs);
        Assert.Null(SyncStatus.AgeNote(next.Local,later));
        Assert.Contains("心跳",SyncStatus.AgeNote(next.Local,later+61*60*1000)!);
    }

    [Fact]
    public void Csv_quotes_commas_and_uses_only_explicit_provider()
    {
        var date=new DateOnly(2026,12,31);
        var rows=new[]{Row() with { SourceId="a,b",ProviderId="vendor" }, Row() with { Model="=SUM(1,2)" }};
        Assert.Contains("\"a,b\"",DailyUsageCsv.Build(rows,date,date,CsvUsageDimension.Source));
        Assert.Contains("\"'=SUM(1,2)\"",DailyUsageCsv.Build(rows,date,date,CsvUsageDimension.Model));
        var provider=DailyUsageCsv.Build(rows,date,date,CsvUsageDimension.Provider);
        Assert.Contains(",vendor,",provider);
        Assert.Contains(",未知供应商,",provider);
    }
    [Fact]
    public void Legacy_inline_quota_is_read_without_upgrading_its_attribution()
    {
        using var home = new LiveTestHome();
        var folder = new UsageSyncFolder(home.Root);
        Directory.CreateDirectory(folder.DevicesPath);
        var id = Guid.NewGuid().ToString("N");
        var legacy = new UsageSyncSnapshot(1,id,"legacy",2,2000,0,[Row()],Quota() with { AttributionVersion=0 });
        File.WriteAllText(Path.Combine(folder.DevicesPath,$"device-{id}.json"),JsonSerializer.Serialize(legacy));
        var read = Assert.Single(folder.Read().Devices);
        Assert.Equal(0,read.Quota!.AttributionVersion);
        Assert.Null(read.HeartbeatAtMs);
        Assert.False(read.QuotaSeparate);
        Assert.Empty(folder.Read().Warnings);
    }

    [Fact]
    public void Quota_and_daily_fields_roundtrip_without_losing_pricing_metadata()
    {
        using var home = new LiveTestHome();
        var folder = new UsageSyncFolder(home.Root);
        var id = Guid.NewGuid().ToString("N");
        var response = new LiveResponse("request",LiveSources.Codex,"agent",null,"model",null,1000,
            100,10,30,50,5,null,true)
            { ProviderId="openai",FastMode=true,CacheWrite1hInputTokens=25 };
        var quota = UsageSyncQuotaData.Capture("fixture",[response],[])! with { AttributionVersion=1 };
        folder.PublishAndRead(id,"fixture",[Row() with { ProviderId="openai" }],0,2000,quota:quota);
        var read = Assert.Single(folder.Read().Devices);
        Assert.Equal("openai",read.Rows.Single().ProviderId);
        Assert.Equal(1,read.Quota!.AttributionVersion);
        var expanded = Assert.Single(UsageSyncQuotaData.ExpandResponses(read.Quota));
        Assert.Equal("openai",expanded.ProviderId);
        Assert.True(expanded.FastMode);
        Assert.Equal(25,expanded.CacheWrite1hInputTokens);
    }
}
