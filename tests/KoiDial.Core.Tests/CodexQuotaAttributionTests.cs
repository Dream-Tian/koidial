
using KoiDial.Live;
using KoiDial.Platform;

namespace KoiDial.Core.Tests;

public sealed class CodexQuotaAttributionTests
{
    private const long T = 1_800_000_000_000;
    private static readonly string A = new('a', 64);
    private static readonly string B = new('b', 64);
    private static string PathFor(LiveTestHome home) => Path.Combine(home.Root, "quota-attribution.json");

    [Fact]
    public void First_seen_switch_logout_and_long_gaps_do_not_bridge_history()
    {
        using var home = new LiveTestHome();
        var attribution = new CodexQuotaAttribution(PathFor(home));
        Assert.False(attribution.Observe(A, T));
        Assert.False(attribution.Covers(A, T-1000, T));
        Assert.True(attribution.Observe(A, T+1000));
        Assert.True(attribution.Covers(A, T, T+1000));
        var version = attribution.Version;
        attribution.Observe(B, T+2000);
        Assert.Equal(version, attribution.Version);
        Assert.False(attribution.Covers(B, T+1000, T+2000));
        attribution.Observe(B, T+3000);
        Assert.True(attribution.Covers(B, T+2000, T+3000));
        attribution.Observe(null, T+4000);
        attribution.Observe(B, T+5000);
        attribution.Observe(B, T+6000);
        Assert.False(attribution.Covers(B,T+3000,T+6000));
        attribution.Observe(B,T+126001);
        attribution.Observe(B,T+127000);
        Assert.False(attribution.Covers(B,T+6000,T+127000));
        Assert.True(attribution.Covers(B,T+126001,T+127000));
    }

    [Fact]
    public void Restart_keeps_only_persisted_intervals_and_does_not_bridge_to_new_run()
    {
        using var home = new LiveTestHome();
        var path = PathFor(home);
        var first = new CodexQuotaAttribution(path);
        first.Observe(A,T);
        first.Observe(A,T+1000);
        var second = new CodexQuotaAttribution(path);
        second.Observe(A,T+2000);
        second.Observe(A,T+3000);
        Assert.True(second.Covers(A,T,T+1000));
        Assert.True(second.Covers(A,T+2000,T+3000));
        Assert.False(second.Covers(A,T+1000,T+3000));
        Assert.False(second.Covers(B,T,T+1000));
    }

    [Fact]
    public void Restart_at_exactly_the_same_timestamp_still_does_not_bridge()
    {
        using var home = new LiveTestHome();
        var first = new CodexQuotaAttribution(PathFor(home));
        first.Observe(A,T);
        first.Observe(A,T+1000);
        var second = new CodexQuotaAttribution(PathFor(home));
        second.Observe(A,T+1000);
        second.Observe(A,T+2000);
        Assert.False(second.Covers(A,T,T+2000));
        Assert.True(second.Covers(A,T,T+1000));
        Assert.True(second.Covers(A,T+1001,T+2000));
    }

    [Fact]
    public void Filter_requires_full_covered_window_and_explicit_openai_provider_or_unknown()
    {
        using var home = new LiveTestHome();
        var a = new CodexQuotaAttribution(PathFor(home));
        a.Observe(A,T);
        for (int i = 1; i <= 6; i++) a.Observe(A,T+i*60_000);
        long end = T+360_000;
        LiveResponse Row(string key, long? start, long finish, string? provider = null) =>
            new LiveResponse(key,"codex","fixture",null,"gpt-test",start,finish,10,0,0,5,0,null,true) { ProviderId = provider };
        var rows = new[] {
            Row("ok",T,T+1000,"openai"),
            Row("unknown",null,T+2000),
            Row("cross-start",T-1,T+3000),
            Row("future",T+2000,end+1),
            Row("third-party",T+1000,T+4000,"zai") };
        var observations = new[] {
            new LiveQuotaObservation("codex", 5, 30, T+300_000,T+200_000,"plus"),
            new LiveQuotaObservation("codex", 5, 50, T+299_999,T+220_000,"plus"),
            new LiveQuotaObservation("codex", 5, 80, T+300_000,T+300_001,"plus"),
            new LiveQuotaObservation("codex", 5, 10, null,T+200_000,"plus") };
        var result = a.Filter(A,new HistoryReadResult(rows,observations,0,0,[]),end);
        Assert.Equal(new[]{"ok","unknown"},result.Responses.Select(r=>r.Key));
        Assert.Equal(30,Assert.Single(result.QuotaObservations).UsedPercent);
        Assert.Empty(a.Filter(B,new HistoryReadResult(rows,observations,0,0,[]),end).Responses);
    }

    [Fact]
    public void Clock_rollback_and_retention_never_allow_future_or_old_ranges()
    {
        using var home = new LiveTestHome();
        var a = new CodexQuotaAttribution(PathFor(home));
        a.Observe(A,T);
        a.Observe(A,T+1000);
        a.Observe(B,T+500);
        a.Observe(B,T+1500);
        Assert.False(a.Covers(A,T,T+1000));
        Assert.True(a.Covers(B,T+500,T+1500));
        a.Observe(A,T+CodexQuotaAttribution.RetentionMs+2000);
        Assert.False(a.Covers(B,T+500,T+1500));
    }

    [Fact]
    public void Invalid_fingerprint_and_corrupt_file_do_not_attribute_data()
    {
        using var home = new LiveTestHome();
        var path = PathFor(home);
        File.WriteAllText(path,"{bad json");
        var a = new CodexQuotaAttribution(path);
        Assert.NotNull(a.PersistenceWarning);
        a.Observe("raw-account-id",T);
        a.Observe("raw-account-id",T+1000);
        Assert.False(a.Covers("raw-account-id",T,T+1000));
        a.Observe(A,T+2000);
        a.Observe(A,T+3000);
        Assert.Null(a.PersistenceWarning);
        Assert.DoesNotContain("raw-account-id",File.ReadAllText(path));
    }
}
