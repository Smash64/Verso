using System.Net;

namespace Verso.Core.Providers;

public sealed record ProviderModel(string Id, string Label)
{
    public string[]? ReasoningLevels { get; init; }
}

public sealed record ProviderReply(string Text, int? InputTokens = null, int? OutputTokens = null, int? CachedInputTokens = null);

public sealed class ProviderOutputLimitException(ProviderReply partial) : IOException("模型达到单次输出上限。")
{
    public ProviderReply Partial { get; } = partial;
}

public interface ITranslationProvider
{
    Task<IReadOnlyList<ProviderModel>> ModelsAsync(CancellationToken cancellationToken = default);
    Task<ProviderReply> CompleteAsync(string model, string instructions, string input, CancellationToken cancellationToken = default);
}

public sealed class ProviderServiceException(string message, HttpStatusCode status, string? code, string? parameter,
    string? bodyShape, string? requestId) : HttpRequestException(message, null, status)
{
    public string? ServiceCode { get; } = code;
    public string? Parameter { get; } = parameter;
    public string? BodyShape { get; } = bodyShape;
    public string? RequestId { get; } = requestId;
}
