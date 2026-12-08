using KYNOVELT.Core;

namespace KYNOVELT.Providers;

public sealed class ChatGptPlanAgentProvider : IStreamingAgentProvider
{
    private readonly ChatGptPlanClient client;
    private readonly Func<ChatGptTokens> getTokens;
    private readonly ChatGptModel model;

    public ChatGptPlanAgentProvider(ChatGptPlanClient client, Func<ChatGptTokens> getTokens, ChatGptModel model)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        this.getTokens = getTokens ?? throw new ArgumentNullException(nameof(getTokens));
        this.model = model ?? throw new ArgumentNullException(nameof(model));
    }

    public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken cancellation) =>
        client.ContinueAsync(getTokens(), model, request, cancellation);

    public Task<AgentReply> ContinueStreamingAsync(
        AgentRequest request,
        Action<ProviderTextDelta> onDelta,
        CancellationToken cancellation) =>
        client.ContinueStreamingAsync(getTokens(), model, request, onDelta, cancellation);
}
