using KoiDial.Platform;
using KoiDial.Settings;
using KoiDial.Live;
using System.Collections.Concurrent;

namespace KoiDial.Core.Tests;

public sealed class CodingPlanAccountTests
{
    [Fact]
    public void Legacy_connections_retain_the_same_credential_id_and_round_trip_multiple_accounts()
    {
        using var home = new LiveTestHome();
        var store = new CrossSettingsStore(home.Root, new LiveSourceDetector(home.Root, "", [], _ => null));
        File.WriteAllText(Path.Combine(home.Root,"app-settings.json"), """{"CodingPlanProviders":["glm-cn","bad","glm-cn","kimi-global"]}""");
        var loaded = store.Load();
        var original = loaded.EffectiveCodingPlanAccounts;
        Assert.Equal(new[] {"glm-cn","kimi-global"}, original.Select(a => a.Id));
        var extra = CodingPlanAccount.Create("glm-cn", "工作", new DateOnly(2031, 3, 1));
        store.Save(loaded with { CodingPlanAccounts = original.Append(extra).ToArray() });
        var reloaded = store.Load();
        Assert.Equal(new[] {"glm-cn","kimi-global",extra.Id}, reloaded.EffectiveCodingPlanAccounts.Select(a => a.Id));
        Assert.Equal(extra, reloaded.EffectiveCodingPlanAccounts.Last());
        Assert.DoesNotContain("Endpoint",File.ReadAllText(Path.Combine(home.Root,"app-settings.json")));
        store.Save(reloaded with { CodingPlanAccounts = [] });
        Assert.Empty(store.Load().EffectiveCodingPlanAccounts);
    }

    [Fact]
    public void Credential_id_cannot_be_reassigned_to_another_provider_or_injected()
    {
        var a = CodingPlanAccount.Create("glm-cn","个人");
        Assert.True(CodingPlanAccount.IsCredentialIdFor(a.Id,"glm-cn"));
        Assert.False(CodingPlanAccount.IsCredentialIdFor(a.Id,"kimi-cn"));
        Assert.False(CodingPlanAccount.IsCredentialId("anything-secret"));
        Assert.Single(CodingPlanAccount.Normalize([a, a, a with { ProviderId = "kimi-cn" }], null));
        Assert.Empty(CodingPlanAccount.Normalize([], ["glm-cn"]));
    }

    [Fact]
    public void Expiry_reminders_are_date_based_and_distinct_from_rolling_quota_resets()
    {
        var today = new DateOnly(2031, 3, 1);
        Assert.Null(CodingPlanAccount.ExpiryNote(null,today));
        Assert.Contains("7 天后到期", CodingPlanAccount.ExpiryNote(today.AddDays(7),today)!);
        Assert.Contains("今天到期", CodingPlanAccount.ExpiryNote(today,today)!);
        Assert.Contains("已过", CodingPlanAccount.ExpiryNote(today.AddDays(-1),today)!);
        Assert.DoesNotContain("天后", CodingPlanAccount.ExpiryNote(today.AddDays(8),today)!);
        var result = new CodingPlanResult("GLM", [new("每周",42,2000000000)], AccountId:"glm-cn", EndsOn:today.AddDays(-1));
        Assert.Single(result.At(1999999999).Windows);
        Assert.Empty(result.At(2000000000).Windows);
        Assert.Contains("重置", result.At(2000000000).Notice!);
    }

    [Fact]
    public async Task Same_provider_accounts_are_isolated_and_targeted_refresh_only_requests_one()
    {
        var a = CodingPlanAccount.Create("glm-cn","个人");
        var b = CodingPlanAccount.Create("glm-cn","工作");
        var clock = new TestTime(DateTimeOffset.UnixEpoch.AddSeconds(2000000000));
        var secret = new Dictionary<string,string> { [a.Id] = "fixture-a", [b.Id] = "fixture-b" };
        var calls = new ConcurrentBag<string>();
        var failB = false;
        var svc = new CodingPlanQuotaService(id => secret[id], (id,key,proxy,ct) =>
        {
            Assert.Equal("glm-cn",id);
            calls.Add(key);
            return Task.FromResult(failB && key == secret[b.Id]
                ? new CodingPlanResult("GLM", [], "授权失效")
                : new CodingPlanResult("GLM", [new("5 小时",key == secret[a.Id] ? 12 : 34,null)]));
        },clock);
        var accounts = new[] { a,b };
        async Task<CodingPlanResult[]> Read(string? only = null) => await svc.ReadAsync(accounts,null,false,CancellationToken.None,only);
        var both = await Read();
        Assert.Equal(2,calls.Count);
        Assert.Equal(new[] {12d,34d}, both.Select(r=>Assert.Single(r.Windows).UsedPercent));
        Assert.Equal(new[]{a.Id,b.Id},both.Select(r=>r.AccountId));
        var aTime = both[0].CheckedAtUnixSeconds;
        clock.Advance(TimeSpan.FromSeconds(30));
        calls.Clear();
        both = await Read();
        Assert.Empty(calls);
        failB = true;
        both = await Read(b.Id);
        Assert.Equal(new[]{secret[b.Id]},calls.ToArray());
        Assert.Single(both[0].Windows);
        Assert.Equal(aTime,both[0].CheckedAtUnixSeconds);
        Assert.Empty(both[1].Windows);
        Assert.Equal("授权失效",both[1].Notice);
        Assert.Equal(clock.GetUtcNow().ToUnixTimeSeconds(),both[1].CheckedAtUnixSeconds);
        calls.Clear();
        accounts = [a];
        both = await Read(b.Id);
        Assert.Equal(a.Id,Assert.Single(both).AccountId);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Expiring_window_is_requeried_before_cache_ttl_and_old_values_are_not_restored_on_failure()
    {
        var a = CodingPlanAccount.Create("minimax-global","工作");
        var clock = new TestTime(DateTimeOffset.UnixEpoch.AddSeconds(2000000000));
        var count = 0;
        var svc = new CodingPlanQuotaService(_ => "fixture", (_,_,_,_) =>
        {
            count++;
            return Task.FromResult(count == 1
                ? new CodingPlanResult("MiniMax",[new("5 小时",99,clock.GetUtcNow().ToUnixTimeSeconds()+10)])
                : new CodingPlanResult("MiniMax",[],"暂时无法查询"));
        },clock);
        var result = await svc.ReadAsync([a],null,false,CancellationToken.None);
        Assert.Single(result[0].Windows);
        clock.Advance(TimeSpan.FromSeconds(10));
        result = await svc.ReadAsync([a],null,false,CancellationToken.None);
        Assert.Equal(2,count);
        Assert.Empty(result[0].Windows);
    }

    private sealed class TestTime(DateTimeOffset current) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan delta) => current += delta;
    }
}
