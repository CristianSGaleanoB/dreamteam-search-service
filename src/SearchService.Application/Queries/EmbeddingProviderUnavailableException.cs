namespace SearchService.Application.Queries;

/// <summary>
/// Raised when text cannot be embedded because the embedding provider is unreachable or misbehaves.
/// </summary>
public sealed class EmbeddingProviderUnavailableException : Exception
{
    public EmbeddingProviderUnavailableException()
    {
    }

    public EmbeddingProviderUnavailableException(string message)
        : base(message)
    {
    }

    public EmbeddingProviderUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
