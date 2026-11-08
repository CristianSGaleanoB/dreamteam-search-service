using SearchService.Infrastructure.Elasticsearch;

namespace SearchService.Api.Tests;

public sealed class ElasticsearchPoCAssetsTests
{
    [Fact]
    public void Seed_fixture_contains_80_unique_indexable_documents()
    {
        var documents = SearchProjectionFixture.Create();

        Assert.Equal(80, documents.Count);
        Assert.Equal(80, documents.Select(document => document.DocumentId).Distinct(StringComparer.Ordinal).Count());
        Assert.All(documents, document =>
        {
            Assert.NotEmpty(document.Title);
            Assert.NotEmpty(document.Content);
            Assert.NotEmpty(document.Tags);
            Assert.NotEmpty(document.Correspondent);
            Assert.NotEmpty(document.DocumentType);
        });
    }

    [Fact]
    public void Compose_file_pins_every_image_to_an_explicit_version()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "docker-compose.elasticsearch.yml")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var images = File.ReadAllLines(Path.Combine(directory.FullName, "docker-compose.elasticsearch.yml"))
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("image:", StringComparison.Ordinal))
            .Select(line => line["image:".Length..].Trim())
            .ToArray();

        Assert.NotEmpty(images);
        Assert.All(images, image =>
        {
            Assert.Contains(':', image);
            Assert.DoesNotContain(":latest", image, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Index_definition_supports_text_filters_suggestions_and_vectors()
    {
        var definition = ElasticsearchIndexDefinition.Create();
        var properties = definition["mappings"]!["properties"]!;

        Assert.Equal("text", properties["title"]!["type"]!.GetValue<string>());
        Assert.Equal("text", properties["content"]!["type"]!.GetValue<string>());
        Assert.Equal("keyword", properties["tags"]!["type"]!.GetValue<string>());
        Assert.Equal("date", properties["createdAt"]!["type"]!.GetValue<string>());
        Assert.Equal("completion", properties["titleSuggest"]!["type"]!.GetValue<string>());
        Assert.Equal("dense_vector", properties["embedding"]!["type"]!.GetValue<string>());
    }
}
