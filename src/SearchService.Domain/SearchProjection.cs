namespace SearchService.Domain;

public sealed record SearchProjection(
    string DocumentId,
    string Title,
    string Content,
    IReadOnlyList<string> Tags,
    string Correspondent,
    string DocumentType,
    DateTimeOffset CreatedAt);
