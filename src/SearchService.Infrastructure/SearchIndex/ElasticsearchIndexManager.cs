using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SearchService.Infrastructure.SearchEngine;

namespace SearchService.Infrastructure.SearchIndex;

public sealed class SearchIndexException(string message) : Exception(message);
internal sealed record SearchWriteTarget(string Index, bool SupportsTimestampSort, bool SupportsAutocomplete,
    bool SupportsVisibility);
public sealed record SearchGenerationIdentity(string Name, string Uuid, bool SupportsTimestampSort);
public enum GenerationSwitchObservation { Original, Replacement, Unexpected }

internal sealed class SearchIndexInspectionException(HttpStatusCode status) : Exception
{
    internal HttpStatusCode Status { get; } = status;
}

public sealed partial class ElasticsearchIndexManager(ISearchEngineTransport transport, string? searchLanguage = null)
{
    private const string GuardPrefix = "paperless-search-guard-";
    private const string RoleGuardPrefix = "paperless-search-role-guard-";
    private const string ReadRoleIndex = ".paperless-search-role-read";
    private const string WriteRoleIndex = ".paperless-search-role-write";

    /// <summary>Initializes or validates an index using atomic alias publication.</summary>
    public Task InitializeAsync(string index, string readAlias, string writeAlias, CancellationToken cancellationToken)
    {
        ValidateName(readAlias);
        ValidateName(writeAlias);
        if (readAlias == writeAlias || index == readAlias || index == writeAlias
            || IsReservedAlias(readAlias) || IsReservedAlias(writeAlias))
        {
            throw new ArgumentException("Index and alias names must be distinct and cannot use the reserved guard prefix.");
        }
        return EnsureAsync(index, readAlias, writeAlias, cancellationToken);
    }

    private static bool IsReservedAlias(string alias)
        => alias.StartsWith(GuardPrefix, StringComparison.Ordinal) || alias.StartsWith(RoleGuardPrefix, StringComparison.Ordinal);

    private static string GuardName(string alias)
        => GuardPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(alias)));

    private static string RoleGuardName(string alias)
        => RoleGuardPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(alias)));

    public static string GenerationGuard(string alias) => GuardName(alias);
    public static string RoleGuard(string alias) => RoleGuardName(alias);

    public async Task<string> GetClusterIdentityAsync(CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, "/", null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new SearchIndexException("Unable to inspect search engine identity.");
        }

        try
        {
            var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var identity = root?["cluster_uuid"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(identity) || identity == "_na_")
            {
                throw new SearchIndexException("Search engine cluster identity is unavailable.");
            }

            return identity;
        }
        catch (JsonException)
        {
            throw new SearchIndexException("Unable to inspect search engine identity.");
        }
    }

    public async Task<SearchGenerationIdentity> GetGenerationIdentityAsync(string index, CancellationToken cancellationToken)
    {
        ValidateName(index);
        using var response = await SendAsync(HttpMethod.Get, $"/{index}", null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new SearchIndexException("Unable to inspect search generation.");
        }

        try
        {
            var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var generation = root?[index];
            var uuid = generation?["settings"]?["index"]?["uuid"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(uuid))
            {
                throw new SearchIndexException("Search generation identity is unavailable.");
            }

            var (version, _, _) = await ValidateExistingAsync(response, index, cancellationToken);
            return new(index, uuid, version == SearchIndexDefinition.Version);
        }
        catch (JsonException)
        {
            throw new SearchIndexException("Unable to inspect search generation.");
        }
    }

    public async Task ValidateGenerationAliasesAsync(
        SearchGenerationIdentity generation,
        string readAlias,
        string writeAlias,
        CancellationToken cancellationToken)
    {
        var current = await GetGenerationIdentityAsync(generation.Name, cancellationToken);
        if (current != generation)
        {
            throw new SearchIndexException("Search generation identity or mapping changed.");
        }

        await ValidateAliasAsync(generation.Name, readAlias, false, cancellationToken, readFilter: true);
        await ValidateAliasAsync(generation.Name, writeAlias, true, cancellationToken);
        await ValidateAliasAsync(generation.Name, GuardName(readAlias), true, cancellationToken);
        await ValidateAliasAsync(generation.Name, GuardName(writeAlias), true, cancellationToken);
        await ValidateAliasAsync(ReadRoleIndex, RoleGuardName(readAlias), true, cancellationToken);
        await ValidateAliasAsync(WriteRoleIndex, RoleGuardName(writeAlias), true, cancellationToken);
    }

    public async Task<GenerationSwitchObservation> ObserveGenerationSwitchAsync(
        SearchGenerationIdentity original,
        SearchGenerationIdentity replacement,
        string readAlias,
        string writeAlias,
        CancellationToken cancellationToken,
        string? temporaryReadAlias = null,
        string? temporaryWriteAlias = null)
    {
        var read = await TryResolveAliasAsync(readAlias, cancellationToken);
        var write = await TryResolveAliasAsync(writeAlias, cancellationToken);
        var originalTopology = read == original.Name && write == original.Name;
        var replacementTopology = read == replacement.Name && write == replacement.Name;

        if (!originalTopology && !replacementTopology)
        {
            return GenerationSwitchObservation.Unexpected;
        }

        var active = replacementTopology ? replacement : original;
        try
        {
            await ValidateGenerationAliasesAsync(active, readAlias, writeAlias, cancellationToken);
            if (replacementTopology)
            {
                await ValidateAliasNotOnGenerationAsync(original.Name, GuardName(readAlias), cancellationToken);
                await ValidateAliasNotOnGenerationAsync(original.Name, GuardName(writeAlias), cancellationToken);
                if (temporaryReadAlias is not null && temporaryWriteAlias is not null)
                {
                    foreach (var alias in new[]
                    {
                        temporaryReadAlias,
                        temporaryWriteAlias,
                        GuardName(temporaryReadAlias),
                        GuardName(temporaryWriteAlias),
                        RoleGuardName(temporaryReadAlias),
                        RoleGuardName(temporaryWriteAlias),
                    })
                    {
                        await ValidateAliasAbsentAsync(alias, cancellationToken);
                    }
                }
                return GenerationSwitchObservation.Replacement;
            }

            await ValidateGenerationAliasesAsync(original, readAlias, writeAlias, cancellationToken);
            await ValidateAliasNotOnGenerationAsync(replacement.Name, GuardName(readAlias), cancellationToken);
            await ValidateAliasNotOnGenerationAsync(replacement.Name, GuardName(writeAlias), cancellationToken);
            if (temporaryReadAlias is not null && temporaryWriteAlias is not null)
            {
                await ValidateGenerationAliasesAsync(replacement, temporaryReadAlias, temporaryWriteAlias, cancellationToken);
            }
            return GenerationSwitchObservation.Original;
        }
        catch (SearchIndexException)
        {
            return GenerationSwitchObservation.Unexpected;
        }
    }

    public async Task<GenerationSwitchObservation> SwitchGenerationAsync(
        SearchGenerationIdentity original,
        SearchGenerationIdentity replacement,
        string readAlias,
        string writeAlias,
        string? temporaryReadAlias,
        string? temporaryWriteAlias,
        CancellationToken cancellationToken)
    {
        if (original.Name == replacement.Name || original.Uuid == replacement.Uuid
            || !replacement.SupportsTimestampSort)
        {
            throw new SearchIndexException("Search generations are not distinct compatible v3 generations.");
        }

        await ValidateGenerationAliasesAsync(original, readAlias, writeAlias, cancellationToken);
        if ((temporaryReadAlias is null) != (temporaryWriteAlias is null))
        {
            throw new SearchIndexException("Both temporary reconstruction aliases are required together.");
        }

        if (temporaryReadAlias is not null && temporaryWriteAlias is not null)
        {
            await ValidateGenerationAliasesAsync(replacement, temporaryReadAlias, temporaryWriteAlias, cancellationToken);
        }
        else
        {
            var current = await GetGenerationIdentityAsync(replacement.Name, cancellationToken);
            if (current != replacement) { throw new SearchIndexException("Replacement generation identity changed."); }
        }

        var actions = new JsonArray
        {
            Remove(original.Name, readAlias),
            Remove(original.Name, writeAlias),
            Remove(original.Name, GuardName(readAlias)),
            Remove(original.Name, GuardName(writeAlias)),
        };
        if (temporaryReadAlias is not null && temporaryWriteAlias is not null)
        {
            actions.Add(Remove(replacement.Name, temporaryReadAlias));
            actions.Add(Remove(replacement.Name, temporaryWriteAlias));
            actions.Add(Remove(replacement.Name, GuardName(temporaryReadAlias)));
            actions.Add(Remove(replacement.Name, GuardName(temporaryWriteAlias)));
            actions.Add(Remove(ReadRoleIndex, RoleGuardName(temporaryReadAlias)));
            actions.Add(Remove(WriteRoleIndex, RoleGuardName(temporaryWriteAlias)));
        }
        actions.Add(Add(replacement.Name, readAlias, false, readFilter: true));
        actions.Add(Add(replacement.Name, writeAlias, true));
        actions.Add(Add(replacement.Name, GuardName(readAlias), true));
        actions.Add(Add(replacement.Name, GuardName(writeAlias), true));

        var responseConfirmed = false;
        try
        {
            using var response = await SendAsync(HttpMethod.Post, "/_aliases", new JsonObject { ["actions"] = actions }, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                var errorsNode = body?["errors"];
                var errors = false;
                var hasErrors = errorsNode is JsonValue errorsValue && errorsValue.TryGetValue<bool>(out errors);
                responseConfirmed = body?["acknowledged"]?.GetValue<bool>() == true
                    && (errorsNode is null || hasErrors && !errors);
            }
        }
        catch (Exception error) when (error is SearchEngineConnectionException or TimeoutException or HttpRequestException or OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested) { throw; }
        }

        var observed = await ObserveGenerationSwitchAsync(
            original,
            replacement,
            readAlias,
            writeAlias,
            cancellationToken,
            temporaryReadAlias,
            temporaryWriteAlias);
        if (responseConfirmed || observed == GenerationSwitchObservation.Replacement)
        {
            return observed;
        }

        return GenerationSwitchObservation.Unexpected;
    }

    private async Task<string?> TryResolveAliasAsync(string alias, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, $"/_alias/{alias}", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) { return null; }
        if (!response.IsSuccessStatusCode) { throw new SearchIndexException("Unable to inspect public search aliases."); }

        try
        {
            var indices = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))?.AsObject();
            if (indices?.Count != 1 || indices.First().Value?["aliases"]?[alias] is null)
            {
                return null;
            }

            return indices.First().Key;
        }
        catch (JsonException)
        {
            throw new SearchIndexException("Unable to inspect public search aliases.");
        }
    }

    private static JsonObject Remove(string index, string alias) => new()
    {
        ["remove"] = new JsonObject { ["index"] = index, ["alias"] = alias, ["must_exist"] = true },
    };

    private static JsonObject Add(string index, string alias, bool isWrite, bool readFilter = false)
    {
        var definition = new JsonObject { ["index"] = index, ["alias"] = alias, ["is_write_index"] = isWrite };
        if (readFilter) { definition["filter"] = ReadFilter(); }
        return new JsonObject { ["add"] = definition };
    }

    public Task PrepareGenerationAsync(string index, CancellationToken cancellationToken)
        => EnsureAsync(index, null, null, cancellationToken);

    internal async Task<SearchWriteTarget> ValidateWriteTargetAsync(string alias, CancellationToken cancellationToken)
    {
        ValidateName(alias);
        using var response = await SendAsync(HttpMethod.Get, $"/_alias/{alias}", null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new SearchIndexInspectionException(response.StatusCode);
        }

        JsonObject? indices;
        try
        {
            indices = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))?.AsObject();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            throw new SearchIndexException("Unable to inspect search write alias.");
        }
        if (indices is null || indices.Count != 1)
        {
            throw new SearchIndexException("Search write alias has an incompatible target.");
        }
        var index = indices.First().Key;
        ValidateName(index);
        ValidateAliasDefinition(indices, index, alias, true, false);
        using var current = await SendAsync(HttpMethod.Get, $"/{index}", null, cancellationToken);
        if (!current.IsSuccessStatusCode)
        {
            throw new SearchIndexInspectionException(current.StatusCode);
        }
        var (version, autocomplete, visibility) = await ValidateExistingAsync(current, index, cancellationToken);
        return new SearchWriteTarget(index, version == SearchIndexDefinition.Version, autocomplete, visibility);
    }

    internal async Task<SearchWriteTarget> ValidateReadTargetAsync(string alias, CancellationToken cancellationToken)
    {
        ValidateName(alias);
        using var response = await SendAsync(HttpMethod.Get, $"/_alias/{alias}", null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new SearchIndexInspectionException(response.StatusCode);
        }

        JsonObject? indices;
        try
        {
            indices = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))?.AsObject();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            throw new SearchIndexException("Unable to inspect search read alias.");
        }
        if (indices is null || indices.Count != 1)
        {
            throw new SearchIndexException("Search read alias has an incompatible target.");
        }

        var index = indices.First().Key;
        ValidateName(index);
        ValidateAliasDefinition(indices, index, alias, false, true);
        using var current = await SendAsync(HttpMethod.Get, $"/{index}", null, cancellationToken);
        if (!current.IsSuccessStatusCode)
        {
            throw new SearchIndexInspectionException(current.StatusCode);
        }

        var (version, autocomplete, visibility) = await ValidateExistingAsync(current, index, cancellationToken);
        return new SearchWriteTarget(index, version == SearchIndexDefinition.Version, autocomplete, visibility);
    }

    private async Task EnsureAsync(string index, string? readAlias, string? writeAlias, CancellationToken cancellationToken)
    {
        ValidateName(index);
        if (IsReservedAlias(index) || index == ReadRoleIndex || index == WriteRoleIndex)
        {
            throw new ArgumentException("The guard prefix is reserved.");
        }
        using var current = await SendAsync(HttpMethod.Get, $"/{index}", null, cancellationToken);
        if (current.StatusCode == HttpStatusCode.OK)
        {
            await ValidateExistingAsync(current, index, cancellationToken);
            await EnsureIndexReadyAsync(index, cancellationToken);
            if (readAlias is not null && writeAlias is not null)
            {
                await EnsureAliasesAsync(index, readAlias, writeAlias, cancellationToken);
            }
            return;
        }

        if (current.StatusCode != HttpStatusCode.NotFound)
        {
            throw new SearchIndexException("Unable to inspect the search index.");
        }

        if (readAlias is not null && writeAlias is not null)
        {
            foreach (var alias in new[] { readAlias, writeAlias })
            {
                using var response = await SendAsync(HttpMethod.Get, $"/_alias/{alias}", null, cancellationToken);
                if (response.StatusCode != HttpStatusCode.NotFound)
                {
                    throw new SearchIndexException("Search aliases already exist or could not be inspected.");
                }
            }
        }

        var body = SearchIndexDefinition.Create(searchLanguage);
        await EnsureTemplatesHaveNoAliasesAsync(index, cancellationToken);
        using var created = await SendAsync(HttpMethod.Put, $"/{index}", body, cancellationToken);
        if (!created.IsSuccessStatusCode)
        {
            throw new SearchIndexException("Unable to create the search index.");
        }

        try
        {
            var result = JsonNode.Parse(await created.Content.ReadAsStringAsync(cancellationToken));
            if (result?["acknowledged"]?.GetValue<bool>() != true)
            {
                throw new SearchIndexException("Index creation was not acknowledged; inspect the index before retrying.");
            }
            if (result["shards_acknowledged"]?.GetValue<bool>() != true)
            {
                throw new SearchIndexException("Index shards are not ready; inspect the index before retrying.");
            }
        }
        catch (JsonException)
        {
            throw new SearchIndexException("Index creation returned an invalid response; inspect the index before retrying.");
        }

        using var confirmed = await SendAsync(HttpMethod.Get, $"/{index}", null, cancellationToken);
        if (confirmed.StatusCode != HttpStatusCode.OK)
        {
            throw new SearchIndexException("Unable to confirm the search index.");
        }

        await ValidateExistingAsync(confirmed, index, cancellationToken);
        await EnsureIndexReadyAsync(index, cancellationToken);
        if (readAlias is not null && writeAlias is not null)
        {
            await EnsureAliasesAsync(index, readAlias, writeAlias, cancellationToken);
        }
    }

    private async Task EnsureIndexReadyAsync(string index, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, $"/_cluster/health/{index}", null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new SearchIndexException("Unable to inspect index shard health.");
        }

        try
        {
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var status = body?["status"]?.GetValue<string>();
            if (status is not ("green" or "yellow") || body?["timed_out"]?.GetValue<bool>() != false)
            {
                throw new SearchIndexException("Search index shards are not ready.");
            }
        }
        catch (JsonException)
        {
            throw new SearchIndexException("Unable to inspect index shard health.");
        }
    }

    private async Task EnsureAliasesAsync(string index, string readAlias, string writeAlias, CancellationToken cancellationToken)
    {
        using var read = await SendAsync(HttpMethod.Get, $"/_alias/{readAlias}", null, cancellationToken);
        using var write = await SendAsync(HttpMethod.Get, $"/_alias/{writeAlias}", null, cancellationToken);
        var missing = read.StatusCode == HttpStatusCode.NotFound && write.StatusCode == HttpStatusCode.NotFound;
        if (!missing && (read.StatusCode != HttpStatusCode.OK || write.StatusCode != HttpStatusCode.OK))
        {
            throw new SearchIndexException("Search aliases have an incompatible state.");
        }
        if (!missing)
        {
            await ValidateAliasAsync(index, readAlias, false, cancellationToken, readFilter: true);
            await ValidateAliasAsync(index, writeAlias, true, cancellationToken);
        }

        await EnsureRoleIndexAsync(ReadRoleIndex, "read", cancellationToken);
        await EnsureRoleIndexAsync(WriteRoleIndex, "write", cancellationToken);
        if (!missing)
        {
            var guards = new[]
            {
                (index, GuardName(readAlias)), (index, GuardName(writeAlias)),
                (ReadRoleIndex, RoleGuardName(readAlias)), (WriteRoleIndex, RoleGuardName(writeAlias)),
            };
            var complete = true;
            foreach (var (guardIndex, guardAlias) in guards)
            {
                using var guard = await SendAsync(HttpMethod.Get, $"/_alias/{guardAlias}", null, cancellationToken);
                if (guard.StatusCode == HttpStatusCode.NotFound) { complete = false; }
                else if (guard.StatusCode != HttpStatusCode.OK) { throw new SearchIndexException("Unable to inspect search alias guards."); }
                else { await ValidateAliasAsync(guardIndex, guardAlias, true, cancellationToken); }
            }
            if (complete) { return; }
        }
        var actions = new JsonArray();
        if (missing)
        {
            actions.Add(new JsonObject { ["add"] = new JsonObject { ["index"] = index, ["alias"] = readAlias, ["is_write_index"] = false, ["filter"] = ReadFilter() } });
            actions.Add(new JsonObject { ["add"] = new JsonObject { ["index"] = index, ["alias"] = writeAlias, ["is_write_index"] = true } });
        }
        foreach (var alias in new[] { readAlias, writeAlias })
        {
            actions.Add(new JsonObject { ["add"] = new JsonObject { ["index"] = index, ["alias"] = GuardName(alias), ["is_write_index"] = true } });
        }
        actions.Add(new JsonObject { ["add"] = new JsonObject { ["index"] = ReadRoleIndex, ["alias"] = RoleGuardName(readAlias), ["is_write_index"] = true } });
        actions.Add(new JsonObject { ["add"] = new JsonObject { ["index"] = WriteRoleIndex, ["alias"] = RoleGuardName(writeAlias), ["is_write_index"] = true } });
        using var result = await SendAsync(HttpMethod.Post, "/_aliases", new JsonObject { ["actions"] = actions }, cancellationToken);
        if (!result.IsSuccessStatusCode)
        {
            throw new SearchIndexException("Unable to initialize search aliases; inspect aliases before retrying.");
        }
        try
        {
            var body = JsonNode.Parse(await result.Content.ReadAsStringAsync(cancellationToken));
            if (body?["acknowledged"]?.GetValue<bool>() != true || body?["errors"]?.GetValue<bool>() == true)
            {
                throw new SearchIndexException("Alias initialization was not acknowledged; inspect aliases before retrying.");
            }
        }
        catch (JsonException)
        {
            throw new SearchIndexException("Alias initialization returned an invalid response; inspect aliases before retrying.");
        }
        await ValidateAliasAsync(index, readAlias, false, cancellationToken, readFilter: true);
        await ValidateAliasAsync(index, writeAlias, true, cancellationToken);
        await ValidateAliasAsync(index, GuardName(readAlias), true, cancellationToken);
        await ValidateAliasAsync(index, GuardName(writeAlias), true, cancellationToken);
        await ValidateAliasAsync(ReadRoleIndex, RoleGuardName(readAlias), true, cancellationToken);
        await ValidateAliasAsync(WriteRoleIndex, RoleGuardName(writeAlias), true, cancellationToken);
    }

    private async Task EnsureRoleIndexAsync(string index, string role, CancellationToken cancellationToken)
    {
        using var existing = await SendAsync(HttpMethod.Get, $"/{index}", null, cancellationToken);
        if (existing.StatusCode == HttpStatusCode.NotFound)
        {
            await EnsureTemplatesHaveNoAliasesAsync(index, cancellationToken);
            var body = new JsonObject
            {
                ["settings"] = new JsonObject { ["index.hidden"] = true, ["number_of_shards"] = 1, ["number_of_replicas"] = 0 },
                ["mappings"] = new JsonObject { ["_meta"] = new JsonObject { ["paperless_search_role"] = role } },
            };
            using var created = await SendAsync(HttpMethod.Put, $"/{index}", body, cancellationToken);
            if (!created.IsSuccessStatusCode && created.StatusCode != HttpStatusCode.BadRequest)
            {
                throw new SearchIndexException("Unable to prepare the internal alias role index.");
            }
        }
        else if (existing.StatusCode != HttpStatusCode.OK)
        {
            throw new SearchIndexException("Unable to inspect the internal alias role index.");
        }
        using var confirmed = await SendAsync(HttpMethod.Get, $"/{index}", null, cancellationToken);
        if (!confirmed.IsSuccessStatusCode)
        {
            throw new SearchIndexException("Unable to confirm the internal alias role index.");
        }
        try
        {
            var body = JsonNode.Parse(await confirmed.Content.ReadAsStringAsync(cancellationToken));
            if (body?[index]?["mappings"]?["_meta"]?["paperless_search_role"]?.GetValue<string>() != role)
            {
                throw new SearchIndexException("Internal alias role index has incompatible metadata.");
            }
        }
        catch (JsonException)
        {
            throw new SearchIndexException("Unable to inspect the internal alias role index.");
        }
    }

    private static JsonObject ReadFilter() => new()
    {
        ["bool"] = new JsonObject { ["must_not"] = new JsonArray { new JsonObject { ["term"] = new JsonObject { ["search_deleted"] = true } } } },
    };

    private async Task ValidateAliasAsync(
        string index,
        string alias,
        bool isWriteIndex,
        CancellationToken cancellationToken,
        bool readFilter = false)
    {
        using var response = await SendAsync(HttpMethod.Get, $"/_alias/{alias}", null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new SearchIndexException("Unable to inspect search aliases.");
        }

        try
        {
            var indices = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))?.AsObject();
            ValidateAliasDefinition(indices, index, alias, isWriteIndex, readFilter);
        }
        catch (JsonException)
        {
            throw new SearchIndexException("Unable to inspect search aliases.");
        }
    }

    private async Task ValidateAliasNotOnGenerationAsync(string index, string alias, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, $"/_alias/{alias}", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) { return; }
        if (!response.IsSuccessStatusCode)
        {
            throw new SearchIndexException("Unable to inspect search aliases.");
        }

        try
        {
            var indices = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))?.AsObject();
            if (indices is null || indices.ContainsKey(index))
            {
                throw new SearchIndexException("A generation guard remains attached to the inactive generation.");
            }
        }
        catch (JsonException)
        {
            throw new SearchIndexException("Unable to inspect search aliases.");
        }
    }

    private async Task ValidateAliasAbsentAsync(string alias, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, $"/_alias/{alias}", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) { return; }
        if (!response.IsSuccessStatusCode)
        {
            throw new SearchIndexException("Unable to inspect search aliases.");
        }
        throw new SearchIndexException("Temporary reconstruction alias or guard remains after activation.");
    }

    private static void ValidateAliasDefinition(JsonObject? indices, string index, string alias, bool isWriteIndex, bool readFilter)
    {
        var definition = indices?[index]?["aliases"]?[alias];
        if (indices is null || indices.Count != 1 || definition?["is_write_index"]?.GetValue<bool>() != isWriteIndex
            || !JsonNode.DeepEquals(definition?["filter"], readFilter ? ReadFilter() : null) || definition?["routing"] is not null
            || definition?["search_routing"] is not null || definition?["index_routing"] is not null)
        {
            throw new SearchIndexException("Search alias points to an unexpected index.");
        }
    }

    private async Task<(string Version, bool Autocomplete, bool Visibility)> ValidateExistingAsync(HttpResponseMessage response,
        string index, CancellationToken cancellationToken)
    {
        try
        {
            var existing = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))?[index];
            var versionNode = existing?["mappings"]?["_meta"]?["paperless_schema_version"];
            string? version = versionNode is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var value) ? value : null;
            var required = version switch
            {
                "2" => SearchIndexDefinition.CreateVersion2(searchLanguage),
                SearchIndexDefinition.Version => SearchIndexDefinition.Create(searchLanguage),
                _ => null,
            };
            bool autocomplete = version == SearchIndexDefinition.Version && SearchIndexDefinition.HasAutocomplete(existing?["mappings"]);
            if (!autocomplete && version == SearchIndexDefinition.Version) { SearchIndexDefinition.RemoveAutocomplete(required!); }
            bool visibility = version == SearchIndexDefinition.Version && SearchIndexDefinition.HasVisibility(existing?["mappings"]);
            if (!visibility && version == SearchIndexDefinition.Version) { SearchIndexDefinition.RemoveVisibility(required!); }
            var blocks = existing?["settings"]?["index"]?["blocks"];
            if (new[] { "read", "write", "read_only", "read_only_allow_delete", "metadata" }.Any(name =>
                string.Equals(blocks?[name]?.ToString(), "true", StringComparison.OrdinalIgnoreCase)))
            {
                throw new SearchIndexException("Search index is blocked for writing; remove the block before retrying.");
            }
            if (existing is null || required is null
                || !Contains(existing["mappings"], required["mappings"])
                || existing["mappings"]?["_source"]?["enabled"]?.GetValue<bool>() == false
                || existing["mappings"]?["_source"]?["mode"] is not null
                    && existing["mappings"]?["_source"]?["mode"]?.ToString() != "stored"
                || existing["mappings"]?["_source"]?["includes"] is not null
                || existing["mappings"]?["_source"]?["excludes"] is not null
                || !RequiredFieldsAreIndexed(existing["mappings"]?["properties"], required["mappings"]?["properties"])
                || !AnalysisMatches(existing["settings"]?["index"]?["analysis"], required["settings"]?["analysis"]))
            {
                throw new SearchIndexException("Existing search index has incompatible mappings.");
            }
            return (version!, autocomplete, visibility);
        }
        catch (JsonException)
        {
            throw new SearchIndexException("Unable to inspect the search index.");
        }
    }

    // Reject unknown settings on the components we use, while allowing unrelated
    // analysis components elsewhere in the index.
    private static bool AnalysisMatches(JsonNode? actual, JsonNode? required)
    {
        if (actual is not JsonObject actualGroups || required is not JsonObject requiredGroups)
        {
            return false;
        }

        foreach (var group in requiredGroups)
        {
            if (group.Value is not JsonObject requiredComponents || actualGroups[group.Key] is not JsonObject actualComponents)
            {
                return false;
            }

            foreach (var component in requiredComponents)
            {
                if (!ExactComponent(actualComponents[component.Key], component.Value))
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static bool ExactComponent(JsonNode? actual, JsonNode? required)
    {
        if (required is JsonObject expected)
        {
            return actual is JsonObject observed && observed.Count == expected.Count
                && expected.All(item => observed.TryGetPropertyValue(item.Key, out var value) && ExactComponent(value, item.Value));
        }
        if (required is JsonArray array)
        {
            return actual is JsonArray observed && observed.Count == array.Count
                && array.Select((item, index) => ExactComponent(observed[index], item)).All(match => match);
        }
        return Contains(actual, required);
    }

    private static bool RequiredFieldsAreIndexed(JsonNode? actual, JsonNode? required)
    {
        if (actual is not JsonObject actualFields || required is not JsonObject requiredFields)
        {
            return false;
        }

        foreach (var field in requiredFields)
        {
            var mapping = actualFields[field.Key];
            if (mapping?["index"]?.GetValue<bool>() == false || mapping?["enabled"]?.GetValue<bool>() == false)
            {
                return false;
            }

            var type = field.Value?["type"]?.GetValue<string>();
            if (type is "long" or "date" or "keyword")
            {
                if (mapping?["doc_values"]?.GetValue<bool>() == false
                    || mapping?["null_value"] is not null || mapping?["ignore_malformed"]?.GetValue<bool>() == true
                    || mapping?["ignore_above"] is not null || mapping?["normalizer"] is not null)
                {
                    return false;
                }
            }
            if (type == "text")
            {
                var options = mapping?["index_options"]?.GetValue<string>();
                if (options is not (null or "positions" or "offsets")
                    || mapping?["search_analyzer"] is not null && mapping["search_analyzer"]?.ToString() != field.Value?["analyzer"]?.ToString()
                    || mapping?["search_quote_analyzer"] is not null && mapping["search_quote_analyzer"]?.ToString() != field.Value?["analyzer"]?.ToString())
                {
                    return false;
                }
            }
            if (type == "date" && mapping?["format"] is not null
                && mapping["format"]?.ToString() != "strict_date_optional_time||epoch_millis")
            {
                return false;
            }

            if (field.Value?["properties"] is not null
                && !RequiredFieldsAreIndexed(mapping?["properties"], field.Value["properties"]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Contains(JsonNode? actual, JsonNode? required)
    {
        if (required is JsonObject fields)
        {
            return actual is JsonObject actualFields && fields.All(field => actualFields.TryGetPropertyValue(field.Key, out var value) && Contains(value, field.Value));
        }

        if (required is JsonArray items)
        {
            return actual is JsonArray actualItems && actualItems.Count == items.Count
                && items.Select((item, index) => Contains(actualItems[index], item)).All(match => match);
        }

        if (required is JsonValue && actual is JsonValue)
        {
            return string.Equals(actual.ToString(), required.ToString(), StringComparison.Ordinal);
        }

        return JsonNode.DeepEquals(actual, required);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path.TrimStart('/'));
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        return await transport.SendAsync(request, cancellationToken);
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || !IndexName().IsMatch(name))
        {
            throw new ArgumentException("Invalid Elasticsearch index or alias name.", nameof(name));
        }
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex IndexName();
}
