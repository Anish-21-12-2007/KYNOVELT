using System.Collections.Immutable;
using KYNOVELT.Core;

namespace KYNOVELT.Providers;

public sealed record ModelCapabilities(bool Text, bool NativeFunctions, ImmutableArray<string> SupportedReasoningSettings)
{
    public static ModelCapabilities TextAndFunctions { get; } = new(true, true, []);
    public bool Vision { get; init; }
    public bool Audio { get; init; }
    public bool Streaming { get; init; }
    public bool StructuredOutput { get; init; }
}
public readonly record struct CredentialReference(Guid Id);
public sealed record ProviderConfiguration(string ProviderId, Uri ApiBaseUrl, ApiProtocol Protocol, string Model,
    ModelCapabilities Capabilities, TimeSpan Timeout, CredentialReference Credential)
{
    public const int DefaultSeconds = 120;
    public Uri Destination => Settings().Destination;
    public ImageRoute ImageRoute => new(Credential.Id, ProviderId, Model, Destination.AbsoluteUri);
    public int? AnthropicMaxTokens { get; init; }
    public string? GeminiThinkingLevel { get; init; }
    public static ImmutableArray<string> GeminiThinkingLevels(ApiProtocol protocol, string baseUrl, string model) =>
        protocol == ApiProtocol.Gemini && baseUrl.TrimEnd('/') == ProviderPreset.For(ProviderKind.Gemini).BaseUrl
            ? model switch
            {
                "gemini-3.1-flash-lite" => ["MINIMAL", "LOW", "MEDIUM", "HIGH"],
                "gemini-3.1-pro-preview" => ["LOW", "MEDIUM", "HIGH"],
                _ => []
            } : [];

    public static ProviderConfiguration From(string name, string baseUrl, string model, int seconds, ApiProtocol protocol)
    {
        if (baseUrl.Length > 2048 || baseUrl.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\') ||
            !Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
            throw new ArgumentException("Invalid provider base URL.");
        var profile = new ProviderConfiguration(name, uri, protocol, model, ModelCapabilities.TextAndFunctions,
            TimeSpan.FromSeconds(seconds), new CredentialReference(Guid.NewGuid()));
        _ = profile.Settings();
        return profile;
    }

    internal ProviderSettings Settings()
    {
        if (Credential.Id == Guid.Empty || !ApiBaseUrl.IsAbsoluteUri || !Capabilities.Text ||
            Timeout.TotalSeconds != Math.Truncate(Timeout.TotalSeconds) || Timeout.TotalSeconds is < 1 or > 120 ||
            AnthropicMaxTokens.HasValue && (Protocol != ApiProtocol.AnthropicMessages || AnthropicMaxTokens is < 1 or > 8192) ||
            GeminiThinkingLevel != null && !GeminiThinkingLevels(Protocol, ApiBaseUrl.AbsoluteUri, Model).Contains(GeminiThinkingLevel))
            throw new ArgumentException("Invalid provider capabilities, credential reference or timeout.");
        return ProviderSettings.From(ProviderId, ApiBaseUrl.AbsoluteUri, Model, (int)Timeout.TotalSeconds, Protocol)
            with { AnthropicMaxTokens = AnthropicMaxTokens, GeminiThinkingLevel = GeminiThinkingLevel };
    }
}

// Keep the reference in configuration. Only this boundary can attach its secret to a client.
public sealed class SessionCredential : IDisposable
{
    private readonly ProviderSettings binding;
    private string? secret;
    public CredentialReference Reference { get; }

    public SessionCredential(ProviderConfiguration config, string secret)
    {
        binding = config.Settings();
        if (!IsValid(secret))
            throw new ArgumentException("Invalid credential.");
        Reference = config.Credential;
        this.secret = secret;
    }

    public static bool IsValid(string? value) => value is { Length: > 0 and <= 4096 } &&
        value.All(c => c is >= '!' and <= '~');

    internal string Resolve(ProviderConfiguration config, ProviderSettings settings)
    {
        if (config.Credential != Reference || binding.Name != settings.Name || binding.Model != settings.Model ||
            binding.Protocol != settings.Protocol || binding.Destination != settings.Destination)
            throw new UnauthorizedAccessException("Credential reference does not match the configured destination.");
        return Volatile.Read(ref secret) ?? throw new ObjectDisposedException(nameof(SessionCredential));
    }

    public void Dispose() => Interlocked.Exchange(ref secret, null);
    public bool MatchesContent(string text) =>
        Volatile.Read(ref secret) is string value && text.Contains(value, StringComparison.Ordinal);
}

// Disposable, process-local connection for one exact provider destination.
public sealed class ProviderConnection : IStreamingAiProvider, IStreamingAgentProvider, IDisposable
{
    private readonly HttpClient client;
    private HttpProvider? adapter;
    private readonly TimeSpan timeout;

    public ProviderConnection(ProviderConfiguration config, SessionCredential credential)
        : this(config, credential, null) { }

    internal ProviderConnection(ProviderConfiguration config, SessionCredential credential, HttpMessageHandler? testTransport)
    {
        var settings = config.Settings() with { NativeFunctions = config.Capabilities.NativeFunctions,
            VisionRoute = config.Capabilities.Vision ? config.ImageRoute : null };
        var secret = credential.Resolve(config, settings);
        timeout = config.Timeout;
        client = testTransport == null ? HttpProvider.CreateClient() : new HttpClient(testTransport);
        adapter = HttpProvider.Create(client, settings, secret);
    }

    public async Task<ProviderReply> RequestAsync(string instruction, CancellationToken cancellation)
    {
        using var network = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        network.CancelAfter(timeout);
        return await Adapter.RequestAsync(instruction, network.Token);
    }

    public async Task<ProviderReply> RequestStreamingAsync(ProviderRequest request, Action<ProviderTextDelta> onDelta, CancellationToken cancellation)
    {
        using var network = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        network.CancelAfter(timeout);
        return await Adapter.RequestStreamingAsync(request, onDelta, network.Token);
    }

    private HttpProvider Adapter => Volatile.Read(ref adapter) ?? throw new ObjectDisposedException(nameof(ProviderConnection));
    public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken cancellation) =>
        Adapter.ContinueAsync(request, cancellation);
    public Task<AgentReply> ContinueStreamingAsync(AgentRequest request, Action<ProviderTextDelta> onDelta, CancellationToken cancellation) =>
        Adapter.ContinueStreamingAsync(request, onDelta, cancellation);
    public Task CheckConnectionAsync(CancellationToken cancellation) => Adapter.CheckConnectionAsync(cancellation);
    public void Dispose()
    {
        Interlocked.Exchange(ref adapter, null);
        client.Dispose();
    }
}
