using System.Text.Json;
using System.Text.RegularExpressions;

namespace SearchService.Infrastructure.SearchIndex;

public sealed partial class ElasticsearchIndexManager
{
    private async Task EnsureTemplatesHaveNoAliasesAsync(string index, CancellationToken cancellationToken)
    {
        using var simulation = await ReadTemplateResponseAsync(HttpMethod.Post, $"_index_template/_simulate_index/{index}", cancellationToken);
        using var legacy = await ReadTemplateResponseAsync(HttpMethod.Get, "_template", cancellationToken);
        using var composable = await ReadTemplateResponseAsync(HttpMethod.Get, "_index_template", cancellationToken);
        using var components = await ReadTemplateResponseAsync(HttpMethod.Get, "_component_template", cancellationToken);

        try
        {
            var simulated = simulation.RootElement;
            if (simulated.ValueKind != JsonValueKind.Object)
            {
                throw new SearchIndexException("Unable to verify index template aliases.");
            }

            bool hasSimulation = simulated.TryGetProperty("template", out var resolved);
            if (hasSimulation)
            {
                if (resolved.ValueKind != JsonValueKind.Object
                    || !resolved.TryGetProperty("aliases", out var aliases)
                    || aliases.ValueKind != JsonValueKind.Object)
                {
                    throw new SearchIndexException("Unable to verify index template aliases.");
                }
                RejectAliases(aliases);
            }
            else if (simulated.EnumerateObject().Any())
            {
                throw new SearchIndexException("Unable to verify index template aliases.");
            }

            if (legacy.RootElement.ValueKind != JsonValueKind.Object
                || !composable.RootElement.TryGetProperty("index_templates", out var templates)
                || templates.ValueKind != JsonValueKind.Array
                || !components.RootElement.TryGetProperty("component_templates", out var componentTemplates)
                || componentTemplates.ValueKind != JsonValueKind.Array)
            {
                throw new SearchIndexException("Unable to verify index template aliases.");
            }

            foreach (var item in legacy.RootElement.EnumerateObject())
            {
                if (MatchesIndex(item.Value, index))
                {
                    RejectTemplateAliases(item.Value);
                }
            }

            var componentByName = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var component in componentTemplates.EnumerateArray())
            {
                var name = component.GetProperty("name").GetString();
                var definition = component.GetProperty("component_template");
                if (string.IsNullOrEmpty(name) || definition.ValueKind != JsonValueKind.Object
                    || !componentByName.TryAdd(name, definition))
                {
                    throw new SearchIndexException("Unable to verify index template aliases.");
                }
            }

            bool matchingComposable = false;
            foreach (var item in templates.EnumerateArray())
            {
                var definition = item.GetProperty("index_template");
                if (!MatchesIndex(definition, index))
                {
                    continue;
                }

                matchingComposable = true;
                if (definition.TryGetProperty("template", out var template))
                {
                    RejectTemplateAliases(template);
                }
                if (definition.TryGetProperty("composed_of", out var references))
                {
                    if (references.ValueKind != JsonValueKind.Array)
                    {
                        throw new SearchIndexException("Unable to verify index template aliases.");
                    }
                    foreach (var reference in references.EnumerateArray())
                    {
                        var name = reference.GetString();
                        if (string.IsNullOrEmpty(name) || !componentByName.TryGetValue(name, out var component))
                        {
                            throw new SearchIndexException("Unable to verify index template aliases.");
                        }
                        RejectTemplateAliases(component.GetProperty("template"));
                    }
                }
            }

            if (matchingComposable && !hasSimulation)
            {
                throw new SearchIndexException("Unable to verify index template aliases.");
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            throw new SearchIndexException("Unable to verify index template aliases.");
        }
    }

    private async Task<JsonDocument> ReadTemplateResponseAsync(HttpMethod method, string path, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(method, path, null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new SearchIndexException("Unable to inspect index templates; check engine permissions and availability.");
        }
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { AllowDuplicateProperties = false }, cancellationToken);
        }
        catch (JsonException)
        {
            throw new SearchIndexException("Unable to verify index template aliases.");
        }
    }

    private static bool MatchesIndex(JsonElement template, string index)
    {
        if (template.ValueKind != JsonValueKind.Object
            || !template.TryGetProperty("index_patterns", out var patterns)
            || patterns.ValueKind != JsonValueKind.Array
            || patterns.GetArrayLength() == 0)
        {
            throw new SearchIndexException("Unable to verify index template aliases.");
        }

        bool matches = false;
        foreach (var item in patterns.EnumerateArray())
        {
            var pattern = item.GetString();
            if (string.IsNullOrEmpty(pattern))
            {
                throw new SearchIndexException("Unable to verify index template aliases.");
            }
            var expression = "^" + Regex.Escape(pattern).Replace(@"\*", ".*", StringComparison.Ordinal) + "$";
            matches |= Regex.IsMatch(index, expression, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }
        return matches;
    }

    private static void RejectTemplateAliases(JsonElement template)
    {
        if (template.ValueKind != JsonValueKind.Object)
        {
            throw new SearchIndexException("Unable to verify index template aliases.");
        }
        if (template.TryGetProperty("aliases", out var aliases))
        {
            RejectAliases(aliases);
        }
    }

    private static void RejectAliases(JsonElement aliases)
    {
        if (aliases.ValueKind != JsonValueKind.Object)
        {
            throw new SearchIndexException("Unable to verify index template aliases.");
        }
        if (aliases.EnumerateObject().Any())
        {
            throw new SearchIndexException("Index templates contain aliases; remove the conflict before retrying.");
        }
    }
}
