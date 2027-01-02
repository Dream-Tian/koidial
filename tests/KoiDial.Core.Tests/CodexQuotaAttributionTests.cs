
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
    public void Confirmation_is_explicit_bounded_persistent_and_revocable_without_changing_observations()
    {
        using var home = new LiveTestHome();
        var path = PathFor(home);
        var a = new CodexQuotaAttribution(path);
        a.Observe(A, T + 120_000);
        a.Observe(A, T + 150_000);
        var oldFile = File.ReadAllText(path);
        var version = a.Version;
        Assert.False(a.Covers(A, T, T + 150_000));
        Assert.True(a.TryConfirmHistory(A, T, T + 150_000, T + 150_000, out var error), error);
        Assert.Equal(oldFile, File.ReadAllText(path));
        Assert.True(a.Version > version);
        Assert.True(a.Covers(A, T, T + 150_000));
        Assert.False(a.Covers(B, T, T + 150_000));
        Assert.False(a.Covers(A, T - 1, T + 150_000));
        a.Observe(A, T + 160_000);
        Assert.True(a.Covers(A, T, T + 160_000));
        var loaded = new CodexQuotaAttribution(path);
        Assert.True(loaded.Covers(A, T, T + 160_000));
        Assert.Single(loaded.ManualRanges(A, T + 160_000));
        loaded.Observe(A, T + 160_001);
        Assert.True(loaded.TryRevokeHistory(A, out error), error);
        Assert.False(loaded.Covers(A, T, T + 160_000));
        Assert.True(loaded.Covers(A, T + 120_000, T + 160_000));
        Assert.Empty(new CodexQuotaAttribution(path).ManualRanges(A, T + 160_001));
    }

    [Fact]
    public void Confirmation_does_not_overwrite_another_automatically_or_manually_confirmed_account()
    {
        using var home = new LiveTestHome();
        var a = new CodexQuotaAttribution(PathFor(home));
        a.Observe(B, T + 1000);
        a.Observe(B, T + 2000);
        Assert.True(a.TryConfirmHistory(B,T,T+2000,T+2000,out _));
        a.Observe(A, T + 3000);
        a.Observe(A, T + 4000);
        Assert.False(a.TryConfirmHistory(A,T,T+4000,T+4000,out _));
        Assert.False(a.TryConfirmHistory(A,T,T+500,T+4000,out _)); // overlaps only B's manual interval
        Assert.False(a.TryConfirmHistory(A,T+1200,T+1800,T+4000,out _)); // overlaps B's observed interval
        Assert.True(a.TryConfirmHistory(A,T+2001,T+4000,T+4000,out _));
        Assert.True(a.Covers(B,T,T+2000));
        Assert.True(a.Covers(A,T+2001,T+4000));
        Assert.False(a.Covers(A,T,T+4000));
        Assert.False(a.TryRevokeHistory(B,out _)); // switched to A
        Assert.True(a.TryRevokeHistory(A,out _));
        Assert.True(a.Covers(B,T,T+2000));
        Assert.False(a.Covers(A,T+2001,T+4000));
    }

    [Fact]
    public void Confirmation_rejects_invalid_bounds_stale_or_missing_observation_and_storage_failure()
    {
        using var home = new LiveTestHome();
        var path = PathFor(home);
        var a = new CodexQuotaAttribution(path);
        Assert.False(a.TryConfirmHistory(A,T-1000,T,T,out _));
        a.Observe(A,T);
        Assert.False(a.TryConfirmHistory(B,T-1000,T,T,out _));
        Assert.False(a.TryConfirmHistory(A,T-1000,T+1,T,out _));
        Assert.False(a.TryConfirmHistory(A,T-CodexQuotaAttribution.RetentionMs-1,T,T,out _));
        Assert.False(a.TryConfirmHistory(A,T,T,T,out _));
        Assert.False(a.TryConfirmHistory(A,T-1000,T,T+CodexQuotaAttribution.MaximumObservationGapMs+1,out _));
        Directory.CreateDirectory(path+".confirmed.json");
        Assert.False(a.TryConfirmHistory(A,T-1000,T,T,out _));
        Assert.False(a.Covers(A,T-1000,T));
        Directory.Delete(path+".confirmed.json");
    }

    [Fact]
    public void Confirmation_filters_only_the_selected_official_codex_interval()
    {
        using var home = new LiveTestHome();
        var a = new CodexQuotaAttribution(PathFor(home));
        a.Observe(A,T+4000);
        LiveResponse Row(string key, long? start, long end, string? provider = null, string source = "codex") =>
            new LiveResponse(key,source,"fixture",null,"gpt-test",start,end,10,0,0,5,0,null,true) { ProviderId = provider };
        var rows = new[] {Row("yes",T,T+2000,"openai"),Row("unknown",null,T+3000),Row("cross",T-1,T+1000),
            Row("future",T+3000,T+4001),Row("other-provider",T,T+1000,"zai"),Row("other-source",T,T+1000,null,"dsh")};
        var windows = new[] {new LiveQuotaObservation("codex",1,20,T+60_000,T+3000,"plus")};
        var history = new HistoryReadResult(rows,windows,0,0,[]);
        Assert.Empty(a.Filter(A,history,T+4000).Responses);
        Assert.True(a.TryConfirmHistory(A,T,T+4000,T+4000,out _));
        var result = a.Filter(A,history,T+4000);
        Assert.Equal(new[]{"yes","unknown"},result.Responses.Select(r=>r.Key));
        Assert.Single(result.QuotaObservations);
        Assert.True(a.TryRevokeHistory(A,out _));
        Assert.Empty(a.Filter(A,history,T+4000).Responses);
    }

    [Fact]
    public void Explicit_confirmation_restores_api_equivalent_amount_and_sync_without_changing_official_percent()
    {
        using var home = new LiveTestHome();
        var a = new CodexQuotaAttribution(PathFor(home));
        long now = T + 3_600_000;
        var response = new LiveResponse("spend","codex","fixture",null,"gpt-6.1-sol",T+5000,T+6000,
            0,0,0,2_000_000,0,null,true) { ProviderId = "openai" };
        var window = new LiveQuotaObservation("codex",300,35,T+18_000_000,now,"plus");
        var h = new HistoryReadResult([response],[window],0,0,[]);
        a.Observe(A,now-1000);
        a.Observe(A,now);
        var estimator = new KoiDial.QuotaEstimate.QuotaEstimator();
        (KoiDial.QuotaEstimate.QuotaWindowEstimate Estimate,KoiDial.History.UsageSyncQuota Quota) Read()
        {
            var scoped = a.Filter(A,h,now);
            var row = Assert.Single(estimator.Estimate(scoped.QuotaObservations,scoped.Responses,now,[window]));
            return (row,KoiDial.History.UsageSyncQuotaData.Capture(A,scoped.Responses,scoped.QuotaObservations)!);
        }
        Assert.Equal(0,Read().Estimate.UsedUsd);
        Assert.True(a.TryConfirmHistory(A,T,now,now,out _));
        var confirmed = Read();
        Assert.Equal(20,confirmed.Estimate.UsedUsd,6);
        Assert.Equal(35,confirmed.Estimate.UsedPercent);
        Assert.NotNull(confirmed.Estimate.CapUsd);
        Assert.Single(confirmed.Quota.Spend);
        Assert.True(a.TryRevokeHistory(A,out _));
        var revoked = Read();
        Assert.Equal(0,revoked.Estimate.UsedUsd);
        Assert.Equal(35,revoked.Estimate.UsedPercent);
        Assert.Empty(revoked.Quota.Spend);
    }

    [Fact]
    public void Clock_rollback_discards_manual_future_interval_and_preserves_revocation_after_reload()
    {
        using var home = new LiveTestHome();
        var path = PathFor(home);
        var a = new CodexQuotaAttribution(path);
        a.Observe(A,T+4000);
        Assert.True(a.TryConfirmHistory(A,T,T+4000,T+4000,out _));
        a.Observe(B,T+2000);
        a.Observe(B,T+3000);
        Assert.False(a.Covers(A,T,T+4000));
        Assert.True(a.Covers(B,T+2000,T+3000));
        Assert.Empty(new CodexQuotaAttribution(path).ManualRanges(A,T+4000));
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
