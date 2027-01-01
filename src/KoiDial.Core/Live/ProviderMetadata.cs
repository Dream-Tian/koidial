using System.Text.Json;

namespace KoiDial.Live;

/// <summary>Only structured route IDs; never infer a provider from a model name or retain URLs/credentials.</summary>
public static class ProviderMetadata
{
    public static string? Normalize(string? value)
    {
        var id = value?.Trim();
        if (string.IsNullOrEmpty(id) || id.Length > 80 || id.Contains("://") ||
            id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/')) ||
            id.StartsWith("sk-", StringComparison.OrdinalIgnoreCase)) return null;
        return id.ToLowerInvariant();
    }

    internal static string? Read(JsonElement value) => Normalize(
        LiveJson.String(value, "provider_id") ?? LiveJson.String(value, "providerId") ??
        LiveJson.String(value, "providerID") ?? LiveJson.String(value, "model_provider") ??
        LiveJson.String(value, "model_provider_id") ?? LiveJson.String(value, "provider"));

    internal static bool? Fast(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;
        if (value.TryGetProperty("fast_mode", out var fast) && fast.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return fast.GetBoolean();
        return (LiveJson.String(value, "service_tier") ?? LiveJson.String(value, "serviceTier"))?.ToLowerInvariant() switch
        {
            "fast" or "priority" => true,
            "default" or "standard" => false,
            _ => null
        };
    }

    internal static long CacheWrite1h(JsonElement usage)
    {
        if (LiveJson.TryObject(usage, "cache_creation", out var creation))
            return LiveJson.Count(creation, "ephemeral_1h_input_tokens");
        return LiveJson.Count(usage, "cache_write_1h_input_tokens");
    }
}
