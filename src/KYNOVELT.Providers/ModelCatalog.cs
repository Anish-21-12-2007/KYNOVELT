using System.Text.Json;
using KYNOVELT.Core;

namespace KYNOVELT.Providers;

public sealed record CatalogModel(string Id, bool? NativeFunctions)
{
    public override string ToString() => Id;
}

public static class ModelCatalog
{
    public static string? GetDestination(ProviderKind kind) =>
        ProviderPreset.IsSupported(kind) ? ProviderPreset.For(kind).BaseUrl + "/models" : null;

    public static Task<IReadOnlyList<CatalogModel>> ListAsync(ProviderKind kind, string key, int seconds, CancellationToken token)
        => ListAsync(kind, key, seconds, token, null);

    internal static async Task<IReadOnlyList<CatalogModel>> ListAsync(
        ProviderKind kind, string key, int seconds, CancellationToken token, HttpMessageHandler? handler)
    {
        var destination = GetDestination(kind);
        if (destination == null || !SessionCredential.IsValid(key) || seconds is < 1 or > 120)
            throw new ProviderFailure("Select a supported preset and supply its API key and a valid timeout.");
        var preset = ProviderPreset.For(kind);
        var models = new Dictionary<string, CatalogModel>(StringComparer.Ordinal);
        const int maxBytes = 4 * 1024 * 1024;
        using var client = handler == null ? HttpProvider.CreateClient(maxBytes) : new HttpClient(handler) { MaxResponseContentBufferSize = maxBytes };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            string? cursor = null;
            for (int page = 0; page < 5; page++)
            {
                string query = cursor == null ? "" :
                    (kind == ProviderKind.Gemini ? "?pageToken=" : "?after_id=") + Uri.EscapeDataString(cursor);
                using var request = new HttpRequestMessage(HttpMethod.Get, destination + query);
                HttpProvider.Authenticate(request, preset.Protocol, key);
                using var response = await client.SendAsync(request, deadline.Token);
                var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token);
                if (!response.IsSuccessStatusCode)
                    throw HttpProvider.Diagnostics((int)response.StatusCode, bytes);
                using var json = JsonDocument.Parse(bytes, FileCreationSchema.JsonOptions);
                var root = json.RootElement;
                foreach (var entry in root.GetProperty(kind == ProviderKind.Gemini ? "models" : "data").EnumerateArray())
                {
                    var id = entry.GetProperty(kind == ProviderKind.Gemini ? "name" : "id").GetString();
                    if (kind == ProviderKind.Gemini)
                    {
                        if (id?.StartsWith("models/", StringComparison.Ordinal) != true ||
                            !entry.TryGetProperty("supportedGenerationMethods", out var methods) ||
                            !methods.EnumerateArray().Any(m => m.GetString() == "generateContent")) continue;
                        id = id[7..];
                    }
                    if (id is not { Length: > 0 and <= 256 } || id.Any(char.IsControl) ||
                        id.Contains(key, StringComparison.Ordinal)) continue;
                    models.TryAdd(id, new(id, null));
                }
                cursor = kind switch
                {
                    ProviderKind.Gemini when root.TryGetProperty("nextPageToken", out var next) => next.GetString(),
                    ProviderKind.Anthropic when root.TryGetProperty("has_more", out var more) && more.GetBoolean()
                        => root.GetProperty("last_id").GetString(),
                    _ => null
                };
                if (string.IsNullOrEmpty(cursor)) break;
                if (cursor.Length > 2048 || cursor.Contains(key, StringComparison.Ordinal))
                    throw new ProviderFailure("Model catalog returned an invalid cursor.");
            }
            return models.Values.OrderBy(m => m.Id, StringComparer.Ordinal).ToArray();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new ProviderFailure("Model refresh timed out."); }
        catch (HttpRequestException)
        { throw new ProviderFailure("Model refresh failed. Check network access and the provider endpoint."); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { throw new ProviderFailure("Provider returned an incompatible model catalog."); }
    }
}
