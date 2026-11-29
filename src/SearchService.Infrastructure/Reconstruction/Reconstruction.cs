using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SearchService.Application.Indexing;
using SearchService.Infrastructure.Messaging;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchIndex;

namespace SearchService.Infrastructure.Reconstruction;

public sealed record RebuildRun(
    string Id,
    string Boundary,
    string Digest,
    string Provider,
    string EnvironmentId,
    string Target,
    string ReadAlias,
    string WriteAlias,
    string TemporaryReadAlias,
    string TemporaryWriteAlias,
    int Expected,
    long Processed,
    string Phase,
    string ValidationResult,
    string? ClusterIdentity = null,
    string? OriginalIndex = null,
    string? OriginalIndexUuid = null,
    string? TargetIndexUuid = null,
    bool OriginalSupportsTimestampSort = false,
    string SourceKind = "Unspecified");

public sealed class Reconstruction(
    ISearchEngineTransport transport,
    ElasticsearchIndexManager manager,
    SearchIndexBootstrap bootstrap,
    ValkeyIndexingStream state,
    string provider,
    string endpoint,
    string read,
    string write,
    string? language)
{
    private static bool SafeName(string value) => Regex.IsMatch(value, @"\A[a-z0-9][a-z0-9._-]{0,180}\z");

    public static string CreateEnvironmentId(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ArgumentException("A credential-free HTTP(S) engine endpoint is required.", nameof(endpoint));
        }

        var identity = $"{uri.Scheme.ToLowerInvariant()}://{uri.IdnHost.ToLowerInvariant()}:{uri.Port}{uri.AbsolutePath.TrimEnd('/')}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    public static void ValidateTarget(Guid id, string target, string read, string write)
    {
        var temporaryRead = target + "-read";
        var temporaryWrite = target + "-write";
        if (id == Guid.Empty || target != $"paperless-rebuild-{id:N}" || !SafeName(read) || !SafeName(write)
            || read == write || new[] { target, temporaryRead, temporaryWrite, read, write }.Distinct().Count() != 5)
        {
            throw new ArgumentException("Invalid or overlapping reconstruction names.");
        }
    }

    public static void ValidateRunIdentity(RebuildRun run, Guid id, string provider, string environmentId, string read, string write)
    {
        ValidateTarget(id, run.Target, read, write);
        if (run.Id != id.ToString("N")
            || run.Provider != provider
            || run.EnvironmentId != environmentId
            || run.ReadAlias != read
            || run.WriteAlias != write
            || run.TemporaryReadAlias != run.Target + "-read"
            || run.TemporaryWriteAlias != run.Target + "-write"
            || run.Expected < 0
            || run.Processed < 0
            || run.Processed > run.Expected
            || run.Phase is not ("Preparing" or "Loading" or "Validating" or "Validated" or "Failed" or "Abandoned")
            || run.ValidationResult is not ("NotValidated" or "Passed" or "Failed")
            || (run.Phase == "Validated") != (run.ValidationResult == "Passed")
            || (run.Phase == "Validated" && run.Processed != run.Expected)
            || !FileReconstructionFeed.IsValidDigest(run.Digest)
            || !Guid.TryParse(run.Boundary, out var boundary)
            || boundary == Guid.Empty)
        {
            throw new InvalidDataException("Reconstruction run belongs to a different engine or configuration.");
        }
    }

    private async Task<JsonNode?> InspectAsync(string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await transport.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) { return null; }
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStreamAsync(ct)) ?? throw new InvalidDataException();
    }

    public async Task<string> InspectTargetAsync(string target, CancellationToken ct)
    {
        if (!SafeName(target) || !target.StartsWith("paperless-rebuild-", StringComparison.Ordinal))
        {
            throw new ArgumentException("Invalid reconstruction target.", nameof(target));
        }

        return await InspectAsync($"/{target}", ct) is null ? "absent" : "present";
    }

    public async Task RunAsync(Guid id, string target, IReconstructionFeed feed, CancellationToken ct)
    {
        ValidateTarget(id, target, read, write);
        var manifest = feed.Manifest.ToArray();
        if (manifest.Length > FileReconstructionFeed.MaximumManifestEntries
            || manifest.Any(root => root.Id <= 0 || root.Revision <= 0)
            || manifest.Select(root => root.Id).Distinct().Count() != manifest.Length
            || !FileReconstructionFeed.IsValidDigest(feed.Digest)
            || !Guid.TryParse(feed.Boundary, out var boundary)
            || boundary == Guid.Empty)
        {
            throw new InvalidDataException("Reconstruction feed metadata is invalid.");
        }

        var temporaryRead = target + "-read";
        var temporaryWrite = target + "-write";
        var run = new RebuildRun(
            id.ToString("N"),
            boundary.ToString("D"),
            feed.Digest,
            provider,
            CreateEnvironmentId(endpoint),
            target,
            read,
            write,
            temporaryRead,
            temporaryWrite,
            manifest.Length,
            0,
            "Preparing",
            "NotValidated",
            SourceKind: feed switch
            {
                FileReconstructionFeed { IsAuthenticated: true } => ReconstructionSource.Paperless,
                FileReconstructionFeed => ReconstructionSource.Fixture,
                _ => "Unsupported",
            });
        await state.BeginRebuildAsync(run, ct);

        try
        {
            await state.EnsureRebuildOwnerAsync(id, ct);
            var active = await InspectAsync($"/_alias/{read},{write}", ct)
                ?? throw new InvalidDataException("Active aliases are missing.");
            var activeRead = await manager.ValidateReadTargetAsync(read, ct);
            var activeWrite = await manager.ValidateWriteTargetAsync(write, ct);
            if (active.AsObject().Count != 1
                || activeRead.Index != activeWrite.Index
                || activeRead.Index == target
                || active[activeRead.Index]?["aliases"]?[read] is null
                || active[activeWrite.Index]?["aliases"]?[write] is null)
            {
                throw new InvalidDataException("Unexpected active alias topology.");
            }

            var clusterIdentity = await manager.GetClusterIdentityAsync(ct);
            var original = await manager.GetGenerationIdentityAsync(activeRead.Index, ct);
            await manager.ValidateGenerationAliasesAsync(original, read, write, ct);
            run = run with
            {
                ClusterIdentity = clusterIdentity,
                OriginalIndex = original.Name,
                OriginalIndexUuid = original.Uuid,
                OriginalSupportsTimestampSort = original.SupportsTimestampSort,
            };
            await state.SaveRebuildAsync(run, false, ct);

            foreach (var name in new[] { target, temporaryRead, temporaryWrite })
            {
                await state.EnsureRebuildOwnerAsync(id, ct);
                if (await InspectAsync($"/{name}", ct) is not null)
                {
                    throw new InvalidOperationException("Reconstruction destination already exists.");
                }
            }

            await state.SaveRebuildAsync(run, false, ct);
            await state.EnsureRebuildOwnerAsync(id, ct);
            await bootstrap.RunAsync(target, temporaryRead, temporaryWrite, ct);

            var targetIdentity = await manager.GetGenerationIdentityAsync(target, ct);
            await manager.ValidateGenerationAliasesAsync(targetIdentity, temporaryRead, temporaryWrite, ct);
            if (!targetIdentity.SupportsTimestampSort)
            {
                throw new InvalidDataException("Replacement generation does not use the required v3 mapping.");
            }
            run = run with { TargetIndexUuid = targetIdentity.Uuid };
            await state.SaveRebuildAsync(run, false, ct);

            async Task VerifyTarget()
            {
                await state.EnsureRebuildOwnerAsync(id, ct);
                var identity = await manager.GetGenerationIdentityAsync(target, ct);
                var resolvedWrite = await manager.ValidateWriteTargetAsync(temporaryWrite, ct);
                var resolvedRead = await manager.ValidateReadTargetAsync(temporaryRead, ct);
                if (resolvedWrite.Index != target || resolvedRead.Index != target
                    || identity.Uuid != run.TargetIndexUuid || !identity.SupportsTimestampSort
                    || !resolvedWrite.SupportsTimestampSort || !resolvedRead.SupportsTimestampSort)
                {
                    throw new InvalidDataException("Replacement generation or aliases are incompatible.");
                }
            }

            await VerifyTarget();
            run = run with { Phase = "Loading" };
            await state.SaveRebuildAsync(run, false, ct);
            var operation = new SearchIndexingRepository(transport, temporaryWrite, language);
            await foreach (var envelope in feed.EventsAsync(ct))
            {
                if (run.Processed >= run.Expected)
                {
                    throw new InvalidDataException("Reconstruction feed contains more events than the manifest.");
                }

                await state.EnsureRebuildOwnerAsync(id, ct);
                var result = await operation.ApplyAsync(envelope, ct);
                if (result is not (IndexingOutcome.Applied or IndexingOutcome.Duplicate))
                {
                    throw new InvalidDataException($"Reconstruction indexing outcome {result}.");
                }

                run = run with { Processed = run.Processed + 1 };
                await state.SaveRebuildAsync(run, false, ct);
            }

            if (!feed.IsComplete || run.Processed != run.Expected)
            {
                throw new InvalidDataException("Reconstruction feed did not complete successfully.");
            }

            run = run with { Phase = "Validating" };
            await state.SaveRebuildAsync(run, false, ct);
            await VerifyTarget();
            var readAlias = await InspectAsync($"/_alias/{temporaryRead}", ct);
            if (readAlias?.AsObject().Count != 1 || readAlias[target]?["aliases"]?[temporaryRead] is null)
            {
                throw new InvalidDataException("Replacement read alias has an unexpected target.");
            }

            await state.EnsureRebuildOwnerAsync(id, ct);
            await PostAsync($"/{target}/_refresh", null, ct);
            await ValidateCountAsync(target, null, manifest.Length, ct);
            await ValidateCountAsync(temporaryRead, null, manifest.Count(root => !root.Deleted), ct);

            foreach (var root in manifest)
            {
                await state.EnsureRebuildOwnerAsync(id, ct);
                var document = await InspectAsync($"/{target}/_doc/{root.Id.ToString(CultureInfo.InvariantCulture)}?_source_includes=rootDocumentId,revision,search_deleted", ct);
                var source = document?["_source"];
                if ((long?)source?["rootDocumentId"] != root.Id
                    || (long?)source?["revision"] != root.Revision
                    || (bool?)source?["search_deleted"] != root.Deleted)
                {
                    throw new InvalidDataException("Reconstruction manifest mismatch.");
                }

                var visible = root.Deleted ? 0 : 1;
                await ValidateCountAsync(temporaryRead,
                    new { query = new { ids = new { values = new[] { root.Id.ToString(CultureInfo.InvariantCulture) } } } },
                    visible,
                    ct);
            }

            if (await manager.GetClusterIdentityAsync(ct) != run.ClusterIdentity
                || run.OriginalIndex is null || run.OriginalIndexUuid is null
                || await manager.GetGenerationIdentityAsync(run.OriginalIndex, ct) is not { } currentOriginal
                || currentOriginal.Uuid != run.OriginalIndexUuid
                || !JsonNode.DeepEquals(active, await InspectAsync($"/_alias/{read},{write}", ct)))
            {
                throw new InvalidOperationException("Public aliases changed during reconstruction.");
            }
            await manager.ValidateGenerationAliasesAsync(currentOriginal, read, write, ct);

            run = run with { Phase = "Validated", ValidationResult = "Passed" };
            await state.SaveRebuildAsync(run, true, ct);
        }
        catch (Exception error)
        {
            try
            {
                if (await state.IsRebuildOwnerAsync(id, CancellationToken.None))
                {
                    var failed = run with { Phase = "Failed", ValidationResult = "Failed" };
                    await state.SaveRebuildAsync(failed, true, CancellationToken.None);
                }
            }
            catch (Exception persistenceError)
            {
                throw new AggregateException("Reconstruction failed and its failure state could not be confirmed.", error, persistenceError);
            }

            throw;
        }
    }

    private async Task<JsonNode> PostAsync(string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (body is not null) { request.Content = JsonContent.Create(body); }
        using var response = await transport.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var result = JsonNode.Parse(await response.Content.ReadAsStreamAsync(ct));
        if ((int?)result?["_shards"]?["failed"] != 0) { throw new InvalidDataException("Incomplete shard response."); }
        return result!;
    }

    private async Task ValidateCountAsync(string alias, object? query, int expected, CancellationToken ct)
    {
        var result = await PostAsync($"/{alias}/_count", query, ct);
        if ((long?)result["count"] != expected) { throw new InvalidDataException("Replacement visibility mismatch."); }
    }

    public async Task AbandonAsync(Guid id, bool originalProcessStopped, CancellationToken ct)
    {
        if (!originalProcessStopped)
        {
            throw new InvalidOperationException("Offline confirmation that the original reconstruction process is stopped is required.");
        }

        var json = await state.RebuildStatusAsync(id, ct) ?? throw new InvalidOperationException("Unknown reconstruction run.");
        var run = JsonSerializer.Deserialize<RebuildRun>(json) ?? throw new InvalidDataException("Invalid reconstruction state.");
        ValidateRunIdentity(run, id, provider, CreateEnvironmentId(endpoint), read, write);
        await state.EnsureRebuildOwnerAsync(id, ct);
        if (run.ValidationResult == "Passed")
        {
            await state.SaveRebuildAsync(run, true, ct);
            return;
        }

        await state.SaveRebuildAsync(run with { Phase = "Abandoned" }, true, ct);
    }
}
