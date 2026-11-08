using SearchService.Domain;

namespace SearchService.Infrastructure.Elasticsearch;

public static class SearchProjectionFixture
{
    private static readonly DateTimeOffset s_firstDocumentDate = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static IReadOnlyList<SearchProjection> Create()
    {
        var categories = new[]
        {
            new DocumentCategory("expense report", "finance", "Acme Corp", "invoice", "Approved expenses and quarterly budget review."),
            new DocumentCategory("employment agreement", "legal", "Globex Ltd", "contract", "Employment terms, signatures and legal obligations."),
            new DocumentCategory("property inspection", "property", "Initech", "report", "Inspection findings and maintenance recommendations."),
            new DocumentCategory("medical reimbursement", "health", "Umbrella Health", "receipt", "Reimbursement request and healthcare payment details."),
            new DocumentCategory("tax declaration", "tax", "Tax Office", "form", "Annual tax declaration and payment calculation."),
            new DocumentCategory("project proposal", "projects", "Wayne Enterprises", "proposal", "Project scope, milestones and delivery estimate."),
            new DocumentCategory("insurance policy", "insurance", "Stark Insurance", "policy", "Policy coverage, premium and renewal conditions."),
            new DocumentCategory("utility bill", "utilities", "Metro Energy", "bill", "Electricity consumption, invoice total and due date."),
        };

        return Enumerable.Range(1, 80)
            .Select(number => CreateDocument(number, categories[(number - 1) % categories.Length]))
            .ToArray();
    }

    private static SearchProjection CreateDocument(int number, DocumentCategory category) => new(
        number.ToString(System.Globalization.CultureInfo.InvariantCulture),
        $"{category.Title} {number:D3}",
        $"{category.Content} Reference {number:D3}. This document is part of the Laboratory 6 search fixture.",
        [category.Tag, number % 2 == 0 ? "archived" : "active"],
        category.Correspondent,
        category.DocumentType,
        s_firstDocumentDate.AddDays(number - 1));

    private sealed record DocumentCategory(
        string Title,
        string Tag,
        string Correspondent,
        string DocumentType,
        string Content);
}
