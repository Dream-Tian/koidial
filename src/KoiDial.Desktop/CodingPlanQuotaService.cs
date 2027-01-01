using KoiDial.Platform;

namespace KoiDial;

/// <summary>Per-account, memory-only quota cache. No provider credential, response body or account metadata is written to sync.</summary>
internal sealed class CodingPlanQuotaService
{
    private readonly Func<string, string?> _readKey;
    private readonly Func<string, string, string?, CancellationToken, Task<CodingPlanResult>> _query;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly Dictionary<string, (DateTimeOffset Time, CodingPlanResult Result)> _cache = [];
    private string? _proxy;

    public CodingPlanQuotaService(Func<string, string?> readKey)
        : this(readKey, new CodingPlanQuotaClient().ReadAsync, TimeProvider.System) { }

    internal CodingPlanQuotaService(Func<string, string?> readKey,
        Func<string, string, string?, CancellationToken, Task<CodingPlanResult>> query, TimeProvider clock)
        => (_readKey, _query, _clock) = (readKey, query, clock);

    public async Task<CodingPlanResult[]> ReadAsync(IReadOnlyList<CodingPlanAccount> accounts, string? proxy, bool force,
        CancellationToken ct, string? onlyAccount = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (proxy != _proxy || force && onlyAccount is null) _cache.Clear();
            _proxy = proxy;
            var wanted = CodingPlanAccount.Normalize(accounts, null);
            foreach (var id in _cache.Keys.Where(id => !wanted.Any(p => p.Id == id)).ToArray()) _cache.Remove(id);
            var now = _clock.GetUtcNow();
            bool Due(CodingPlanAccount a) => !_cache.TryGetValue(a.Id, out var hit)
                || now - hit.Time >= TimeSpan.FromMinutes(5)
                || hit.Result.Windows.Any(w => w.ResetsAt > hit.Time.ToUnixTimeSeconds() && w.ResetsAt <= now.ToUnixTimeSeconds());
            var needed = wanted.Where(p => onlyAccount is not null ? p.Id == onlyAccount : Due(p)).ToArray();
            using var limit = new SemaphoreSlim(4);
            async Task<(DateTimeOffset Time, CodingPlanResult Result)> Query(CodingPlanAccount a)
            {
                await limit.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var title = a.Provider.Title;
                    var key = await Task.Run(() => _readKey(a.Id), ct).ConfigureAwait(false);
                    var result = string.IsNullOrWhiteSpace(key)
                        ? new CodingPlanResult(title, [], "请重新连接账号")
                        : await _query(a.ProviderId, key, proxy, ct).ConfigureAwait(false);
                    return (_clock.GetUtcNow(), result);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    return (_clock.GetUtcNow(), new CodingPlanResult(a.Provider.Title, [], "暂时无法读取本机凭据或配额"));
                }
                finally { limit.Release(); }
            }

            var results = await Task.WhenAll(needed.Select(Query)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < needed.Length; ++i) _cache[needed[i].Id] = results[i];
            now = _clock.GetUtcNow();
            return wanted.Select(a =>
            {
                var raw = _cache.TryGetValue(a.Id, out var hit)
                    ? hit.Result with { CheckedAtUnixSeconds = hit.Time.ToUnixTimeSeconds() }
                    : new CodingPlanResult(a.Provider.Title, [], "等待首次查询");
                return (raw with { AccountId = a.Id, AccountName = a.Name, EndsOn = a.EndsOn }).At(now.ToUnixTimeSeconds());
            }).ToArray();
        }
        finally { _gate.Release(); }
    }
}
