namespace QuestionsHub.Blazor.Infrastructure.AgentApi;

/// <summary>
/// A refusal of the agent API, thrown by its services: <see cref="StatusCode"/> is the HTTP status and the message is the
/// text both transports answer with. REST maps it in one place (<c>Respond</c>), MCP in another (<c>AgentMcpTools.Call</c>).
/// </summary>
/// <param name="retryAfterSeconds">The <c>Retry-After</c> hint of a 429 or 503.</param>
public sealed class AgentApiException(int statusCode, string message, int? retryAfterSeconds = null) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;

    /// <summary>The operation that a changeset was refused for.</summary>
    public int? OperationIndex { get; init; }

    /// <summary>The publish warnings that a publication was refused for.</summary>
    public IReadOnlyList<string>? Warnings { get; init; }
}
