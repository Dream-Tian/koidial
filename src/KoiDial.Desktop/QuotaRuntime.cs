using System.Text.Json;
using KoiDial.Live;
using KoiDial.Platform;
using KoiDial.Settings;

namespace KoiDial;

internal sealed record QuotaRuntimeSnapshot(
    ChatGptQuotaSnapshot? ChatGpt,
    long? ChatGptCheckedAtUnixSeconds,
    IReadOnlyList<ZaiStartPlanQuotaSnapshot> StartPlans,
    IReadOnlyList<CodingPlanResult> CodingPlans);

/// <summary>Application lifetime raw quota coordinator. No UI or persistent quota cache.</summary>
internal sealed class QuotaRuntime
{
    private readonly Func<bool> _hasLogin;
    private readonly Func<string?> _accountKey;
    private readonly Func<CrossAppSettings,CancellationToken,Task<ChatGptQuotaSnapshot>> _readChat;
    private readonly Func<IReadOnlyList<CodingPlanAccount>,string?,bool,CancellationToken,string?,Task<CodingPlanResult[]>> _readPlans;
    private readonly Func<IReadOnlyList<ZaiStartPlanQuotaSnapshot>> _readStart;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly object _stateGate = new();
    private Scope? _scope;
    private long _generation;
    private QuotaRuntimeSnapshot _last = new(null, null, [], []);
    private ChatScope? _lastChatScope;

    private sealed record ChatScope(bool Enabled, bool HasLogin, string? AccountKey, string Proxy, string Base, string Approval);
    private sealed record Scope(ChatScope Chat, bool Start, string Accounts);

    public QuotaRuntime() : this(new ChatGptQuotaClient(), new CodingPlanQuotaService(CodingPlanCredentials.Get), new ZaiStartPlanQuotaClient()) { }

    private QuotaRuntime(ChatGptQuotaClient chat, CodingPlanQuotaService plans, ZaiStartPlanQuotaClient start)
        : this(() => ChatGptQuotaClient.HasOfficialLogin, () => ChatGptQuotaClient.CurrentAccountKey,
            (settings, ct) => chat.ReadAsync(settings.ChatGptBaseUrl, settings.EffectiveProxyAddress, ct, settings.ApprovedChatGptOrigin),
            plans.ReadAsync, start.ReadLatestPerProvider, TimeProvider.System) { }

    internal QuotaRuntime(Func<bool> hasLogin, Func<string?> accountKey,
        Func<CrossAppSettings,CancellationToken,Task<ChatGptQuotaSnapshot>> readChat,
        Func<IReadOnlyList<CodingPlanAccount>,string?,bool,CancellationToken,string?,Task<CodingPlanResult[]>> readPlans,
        Func<IReadOnlyList<ZaiStartPlanQuotaSnapshot>> readStart, TimeProvider clock)
        => (_hasLogin, _accountKey, _readChat, _readPlans, _readStart, _clock) =
            (hasLogin, accountKey, readChat, readPlans, readStart, clock);

    private ChatScope CaptureChatScope(CrossAppSettings s) =>
        new(s.ChatGptQuotaEnabled, s.ChatGptQuotaEnabled && _hasLogin(),
            s.ChatGptQuotaEnabled ? _accountKey() : null, s.EffectiveProxyAddress, s.ChatGptBaseUrl, s.ApprovedChatGptOrigin);

    public async Task<QuotaRuntimeSnapshot> ReadAsync(CrossAppSettings settings, bool force,
        CancellationToken ct, string? onlyAccount = null)
    {
        ct.ThrowIfCancellationRequested();
        var accounts = settings.EffectiveCodingPlanAccounts.ToArray();
        var scope = new Scope(CaptureChatScope(settings), settings.IsLiveSourceEnabled(LiveSources.ZCode),
            JsonSerializer.Serialize(accounts));
        long generation;
        lock (_stateGate)
        {
            if (_scope != scope) { _scope = scope; ++_generation; }
            generation = _generation;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_stateGate) if (generation != _generation) throw new OperationCanceledException("Quota settings changed.");
            var chatScope = scope.Chat;
            var previousChat = chatScope.Enabled && chatScope.HasLogin && chatScope.AccountKey != null && _lastChatScope == chatScope
                ? _last.ChatGpt : null;
            var previousCheck = previousChat is null ? null : _last.ChatGptCheckedAtUnixSeconds;
            async Task<(ChatGptQuotaSnapshot? Value, long? Checked)> Chat()
            {
                if (!chatScope.Enabled || !chatScope.HasLogin) return (null, null);
                if (onlyAccount is not null) return (previousChat, previousCheck);
                try
                {
                    var result = await _readChat(settings, ct).ConfigureAwait(false);
                    return (result, _clock.GetUtcNow().ToUnixTimeSeconds());
                }
                catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
                {
                    return (new("ChatGPT 配额暂时无法读取", null, false, null, null), _clock.GetUtcNow().ToUnixTimeSeconds());
                }
            }

            async Task<IReadOnlyList<ZaiStartPlanQuotaSnapshot>> Start()
            {
                if (!scope.Start) return [];
                if (onlyAccount is not null) return _last.StartPlans;
                try { return await Task.Run(_readStart, ct).ConfigureAwait(false); }
                catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException) { return []; }
            }

            var chatTask = Chat();
            var startTask = Start();
            var codingTask = _readPlans(accounts, settings.EffectiveProxyAddress, force, ct, onlyAccount);
            await Task.WhenAll(chatTask, startTask, codingTask).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var (chat, checkedAt) = await chatTask.ConfigureAwait(false);
            var latestScope = CaptureChatScope(settings);
            if (latestScope != chatScope || chat is { LoggedIn: true } && chat.AccountKey != latestScope.AccountKey)
            {
                chat = null;
                checkedAt = null;
            }
            var now = _clock.GetUtcNow().ToUnixTimeSeconds();
            var startPlans = (await startTask.ConfigureAwait(false)).Select(p => p.ActiveAt(now))
                .OfType<ZaiStartPlanQuotaSnapshot>().ToArray();
            var codingPlans = await codingTask.ConfigureAwait(false);
            var wanted = accounts.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            var result = new QuotaRuntimeSnapshot(chat, checkedAt, startPlans,
                codingPlans.Where(p => p.AccountId is not null && wanted.Contains(p.AccountId))
                    .Select(p => p.At(now)).ToArray());
            lock (_stateGate)
            {
                ct.ThrowIfCancellationRequested();
                if (generation != _generation) throw new OperationCanceledException("Quota settings changed.");
                _last = result;
                _lastChatScope = latestScope;
                return result;
            }
        }
        finally { _gate.Release(); }
    }
}
