namespace KoiDial.Platform;

/// <summary>Local connection metadata. The credential is stored separately by this stable, provider-bound ID.</summary>
public sealed record CodingPlanAccount(string Id, string ProviderId, string Name, DateOnly? EndsOn = null)
{
    public const int MaxAccounts = 32;
    public const int MaxNameLength = 32;
    [System.Text.Json.Serialization.JsonIgnore]
    public CodingPlanProvider Provider => CodingPlanProvider.All.Single(p => p.Id == ProviderId);
    [System.Text.Json.Serialization.JsonIgnore]
    public string Title => $"{Provider.Title} · {Name}";

    public static CodingPlanAccount Create(string providerId, string name, DateOnly? endsOn = null)
    {
        if (!CodingPlanProvider.All.Any(p => p.Id == providerId))
            throw new ArgumentException("未知的供应商");
        return new($"{providerId}:{Guid.NewGuid():N}", providerId, NormalizeName(name), endsOn);
    }

    public static string NormalizeName(string? name)
    {
        var cleaned = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0) return "默认账号";
        return cleaned.Length <= MaxNameLength ? cleaned : cleaned[..MaxNameLength];
    }

    public static bool IsCredentialIdFor(string? id, string? providerId) =>
        id is not null && providerId is not null &&
        CodingPlanProvider.All.Any(p => p.Id == providerId) &&
        (id == providerId || id.StartsWith(providerId + ":", StringComparison.Ordinal) &&
         Guid.TryParseExact(id[(providerId.Length + 1)..], "N", out _));

    public static bool IsCredentialId(string? id) => CodingPlanProvider.All.Any(p => IsCredentialIdFor(id, p.Id));

    public static CodingPlanAccount[] Normalize(IEnumerable<CodingPlanAccount>? accounts, IEnumerable<string>? legacy)
    {
        // A null list denotes a legacy settings file. An explicitly empty new list must never resurrect removed accounts.
        accounts ??= (legacy ?? []).Select(id => new CodingPlanAccount(id, id, "默认账号"));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return accounts.Where(a => a is not null && IsCredentialIdFor(a.Id, a.ProviderId) && seen.Add(a.Id))
            .Take(MaxAccounts).Select(a => a with { Name = NormalizeName(a.Name) }).ToArray();
    }

    public static string? ExpiryNote(DateOnly? endsOn, DateOnly today)
    {
        if (endsOn is not { } date) return null;
        var days = date.DayNumber - today.DayNumber;
        return days switch
        {
            < 0 => $"记录到期日 {date:MM/dd} 已过，请核对是否续订",
            0 => "手动记录 · 今天到期",
            <= 7 => $"手动记录 · {days} 天后到期（{date:MM/dd}）",
            _ => $"手动记录到期日 {date:yyyy/MM/dd}"
        };
    }
}
