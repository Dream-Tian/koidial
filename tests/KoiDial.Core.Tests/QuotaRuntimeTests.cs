using KoiDial.Live;
using KoiDial.Platform;
using KoiDial.Settings;

namespace KoiDial.Core.Tests;

public class QuotaRuntimeTests
{
    [Fact]
    public async Task Targeted_refresh_reuses_only_matching_chat_and_enabled_start_plan()
    {
        string account = "old";
        int chatCalls = 0, startCalls = 0;
        var planCalls = new List<string?>();
        var plan = CodingPlanAccount.Create("glm-cn", "fixture");
        var runtime = new QuotaRuntime(() => true, () => account,
            (_, _) =>
            {
                ++chatCalls;
                return Task.FromResult(new ChatGptQuotaSnapshot("ok", "Plus", true, new(20, 18000, null), null) { AccountKey = account });
            },
            (accounts, _, _, _, only) =>
            {
                planCalls.Add(only);
                return Task.FromResult(accounts.Select(a => new CodingPlanResult("GLM", [new("5h", 10, null)], AccountId: a.Id)).ToArray());
            },
            () =>
            {
                Interlocked.Increment(ref startCalls);
                return [new("Z.ai", "Start", [new("GLM", "token", 10, 1, 9, DateTimeOffset.UtcNow.ToUnixTimeSeconds()+3600)], DateTimeOffset.UtcNow.ToUnixTimeSeconds())];
            }, TimeProvider.System);

        var settings = new CrossAppSettings(CodingPlanAccounts: [plan], ExplicitlyEnabledLiveSources:[LiveSources.ZCode]);
        var first = await runtime.ReadAsync(settings, false, CancellationToken.None);
        Assert.NotNull(first.ChatGpt);
        Assert.NotNull(first.ChatGptCheckedAtUnixSeconds);
        Assert.Single(first.StartPlans);
        var one = await runtime.ReadAsync(settings, true, CancellationToken.None, plan.Id);
        Assert.Equal(1, chatCalls);
        Assert.Equal(1, startCalls);
        Assert.Equal(first.ChatGptCheckedAtUnixSeconds, one.ChatGptCheckedAtUnixSeconds);
        Assert.Equal(plan.Id, planCalls.Last());
        account = "new";
        one = await runtime.ReadAsync(settings, true, CancellationToken.None, plan.Id);
        Assert.Null(one.ChatGpt);
        Assert.Null(one.ChatGptCheckedAtUnixSeconds);
        one = await runtime.ReadAsync(settings with { ChatGptQuotaEnabled = false, ExplicitlyEnabledLiveSources = [] }, true, CancellationToken.None, plan.Id);
        Assert.Null(one.ChatGpt);
        Assert.Empty(one.StartPlans);
    }

    [Fact]
    public async Task Changed_network_scope_cannot_commit_an_inflight_old_result()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new QuotaRuntime(() => true, () => "account",
            async (settings, ct) =>
            {
                if (settings.ChatGptBaseUrl.Length == 0)
                {
                    entered.SetResult();
                    await release.Task.WaitAsync(ct);
                }
                return new ChatGptQuotaSnapshot(settings.ChatGptBaseUrl, "Plus", true, new(1, 18000, null), null) { AccountKey = "account" };
            }, (_,_,_,_,_) => Task.FromResult(Array.Empty<CodingPlanResult>()), () => [], TimeProvider.System);
        var oldSettings = new CrossAppSettings();
        var first = runtime.ReadAsync(oldSettings, false, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = runtime.ReadAsync(oldSettings with { ChatGptBaseUrl = "https://example.com" }, false, CancellationToken.None);
        release.SetResult();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first);
        Assert.Equal("https://example.com", (await second).ChatGpt!.Message);
    }
}
