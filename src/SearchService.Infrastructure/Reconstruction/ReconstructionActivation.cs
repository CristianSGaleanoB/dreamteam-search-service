using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using SearchService.Application.Indexing;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchIndex;

namespace SearchService.Infrastructure.Reconstruction;

public sealed record FixtureActivationConfirmations(
    bool FixtureOnly,
    bool WritersStopped,
    bool PublicationDrained,
    bool IntegrityReviewed);

public sealed record ActivationRun(
    string Id,
    string RebuildId,
    string Mode,
    string Provider,
    string EnvironmentId,
    string ClusterIdentity,
    string OriginalIndex,
    string OriginalIndexUuid,
    bool OriginalSupportsTimestampSort,
    string TargetIndex,
    string TargetIndexUuid,
    string Boundary,
    string Digest,
    string ReadAlias,
    string WriteAlias,
    string TemporaryReadAlias,
    string TemporaryWriteAlias,
    bool WritersStopped,
    bool PublicationDrained,
    bool IntegrityReviewed,
    bool AuthoritativeEvidenceEstablished,
    string Phase,
    string Outcome);

public interface IActivationState
{
    Task<string?> RebuildStatusAsync(Guid run, CancellationToken ct);
    Task<string?> ActivationStatusAsync(Guid run, CancellationToken ct);
    Task<bool> IsActivationOwnerAsync(Guid run, CancellationToken ct);
    Task BeginActivationAsync(ActivationRun run, CancellationToken ct);
    Task SaveActivationAsync(ActivationRun run, bool release, CancellationToken ct);
    Task EnsureActivationOwnerAsync(Guid run, CancellationToken ct);
    Task ClaimActivationRecoveryAsync(Guid run, CancellationToken ct);
}

public sealed class ReconstructionActivation(
    ISearchEngineTransport transport,
    ElasticsearchIndexManager manager,
    IActivationState state,
    string provider,
    string endpoint,
    string read,
    string write,
    bool developmentEnvironment)
{
    private readonly string _environmentId = Reconstruction.CreateEnvironmentId(endpoint);

    public async Task ActivateFixtureAsync(
        Guid rebuildId,
        string snapshotPath,
        string digest,
        FixtureActivationConfirmations confirmations,
        CancellationToken ct)
    {
        ValidateFixtureGate(confirmations);
        var rebuild = await ReadRebuildAsync(rebuildId, ct);
        Reconstruction.ValidateRunIdentity(rebuild, rebuildId, provider, _environmentId, read, write);
        EnsureFixtureRebuild(rebuild, rebuildId);

        using var feed = new FileReconstructionFeed(snapshotPath, digest);
        if (feed.Digest != rebuild.Digest || feed.Boundary != rebuild.Boundary
            || feed.Manifest.Count != rebuild.Expected)
        {
            throw new InvalidDataException("Activation snapshot does not match the validated reconstruction.");
        }

        var original = new SearchGenerationIdentity(
            rebuild.OriginalIndex!,
            rebuild.OriginalIndexUuid!,
            rebuild.OriginalSupportsTimestampSort);
        var replacement = new SearchGenerationIdentity(rebuild.Target, rebuild.TargetIndexUuid!, true);
        await ValidatePreSwitchStateAsync(rebuild, original, replacement, feed, ct);

        var run = new ActivationRun(
            rebuildId.ToString("N"),
            rebuild.Id,
            "Fixture",
            provider,
            _environmentId,
            rebuild.ClusterIdentity!,
            original.Name,
            original.Uuid,
            original.SupportsTimestampSort,
            replacement.Name,
            replacement.Uuid,
            rebuild.Boundary,
            rebuild.Digest,
            read,
            write,
            rebuild.TemporaryReadAlias,
            rebuild.TemporaryWriteAlias,
            confirmations.WritersStopped,
            confirmations.PublicationDrained,
            confirmations.IntegrityReviewed,
            false,
            "Switching",
            "Atomic alias switch intent persisted; outcome not yet observed.");

        await state.BeginActivationAsync(run, ct);
        await state.EnsureActivationOwnerAsync(rebuildId, ct);
        await VerifyEngineIdentitiesAsync(rebuild.ClusterIdentity!, original, replacement, ct);
        await manager.ValidateGenerationAliasesAsync(original, read, write, ct);
        await manager.ValidateGenerationAliasesAsync(replacement, rebuild.TemporaryReadAlias, rebuild.TemporaryWriteAlias, ct);
        await state.EnsureActivationOwnerAsync(rebuildId, ct);

        GenerationSwitchObservation observed;
        try
        {
            observed = await manager.SwitchGenerationAsync(
                original,
                replacement,
                read,
                write,
                rebuild.TemporaryReadAlias,
                rebuild.TemporaryWriteAlias,
                ct);
        }
        catch (Exception switchError) when (switchError is SearchIndexException
            or SearchEngineConnectionException or TimeoutException or HttpRequestException or JsonException)
        {
            try
            {
                observed = await manager.ObserveGenerationSwitchAsync(
                    original,
                    replacement,
                    read,
                    write,
                    ct,
                    rebuild.TemporaryReadAlias,
                    rebuild.TemporaryWriteAlias);
            }
            catch (Exception inspectionError) when (inspectionError is SearchIndexException
                or SearchEngineConnectionException or TimeoutException or HttpRequestException or JsonException)
            {
                await SaveRecoveryRequiredAsync(run, "Switch response and effective topology could not be confirmed.", ct);
                throw new AggregateException("Activation outcome is uncertain; recover it after restoring engine connectivity.", switchError, inspectionError);
            }

            if (observed == GenerationSwitchObservation.Replacement)
            {
                await SaveActivatedAsync(run, "Replacement topology verified after an uncertain switch response.", ct);
                return;
            }
            if (observed == GenerationSwitchObservation.Original)
            {
                await SaveRecoveryRequiredAsync(run, "Uncertain switch outcome observed the original topology; engine-side quiescence and manual inspection are required.", ct);
                throw new InvalidOperationException("The original aliases are present, but the earlier alias request may still be executing. Recovery is blocked until engine quiescence is confirmed.");
            }

            await SaveRecoveryRequiredAsync(run, "Switch response was uncertain and observed topology is mixed or incompatible.", ct);
            throw new InvalidOperationException("Activation requires explicit recovery; aliases were not changed again.");
        }

        switch (observed)
        {
            case GenerationSwitchObservation.Replacement:
                await SaveActivatedAsync(run, "Replacement public aliases and generation guards verified.", ct);
                return;
            case GenerationSwitchObservation.Original:
                await SaveFailedAsync(run, "Original topology remains active; the switch was not retried.", ct);
                throw new InvalidOperationException("Search generation activation did not take effect.");
            default:
                await SaveRecoveryRequiredAsync(run, "Observed topology is mixed or incompatible.", ct);
                throw new InvalidOperationException("Activation requires explicit recovery; aliases were not changed again.");
        }
    }

    public async Task RecoverFixtureAsync(
        Guid activationId,
        FixtureActivationConfirmations confirmations,
        bool originalProcessStopped,
        CancellationToken ct)
    {
        if (!originalProcessStopped)
        {
            throw new InvalidOperationException("Offline confirmation that the original activation process is stopped is required.");
        }
        ValidateFixtureGate(confirmations);
        var json = await state.ActivationStatusAsync(activationId, ct)
            ?? throw new InvalidOperationException("Unknown activation run.");
        var run = JsonSerializer.Deserialize<ActivationRun>(json)
            ?? throw new InvalidDataException("Invalid activation state.");
        ValidateActivationIdentity(run, activationId);
        var ownerActive = await state.IsActivationOwnerAsync(activationId, ct);
        if (run.Phase is not ("Switching" or "RecoveryRequired") && !ownerActive)
        {
            throw new InvalidOperationException("Activation is not awaiting recovery.");
        }

        await state.ClaimActivationRecoveryAsync(activationId, ct);
        var original = new SearchGenerationIdentity(run.OriginalIndex, run.OriginalIndexUuid, run.OriginalSupportsTimestampSort);
        var replacement = new SearchGenerationIdentity(run.TargetIndex, run.TargetIndexUuid, true);
        GenerationSwitchObservation observed;
        try
        {
            await VerifyEngineIdentitiesAsync(run.ClusterIdentity, original, replacement, ct);
            observed = await manager.ObserveGenerationSwitchAsync(
                original,
                replacement,
                read,
                write,
                ct,
                run.TemporaryReadAlias,
                run.TemporaryWriteAlias);
        }
        catch (Exception error) when (error is SearchIndexException or SearchEngineConnectionException
            or TimeoutException or HttpRequestException or JsonException or InvalidDataException)
        {
            await SaveRecoveryRequiredAsync(run, "Recovery could not verify engine identity or complete alias topology.", ct);
            throw new InvalidOperationException("Activation remains unresolved; preserve the write barrier and inspect status.", error);
        }

        switch (observed)
        {
            case GenerationSwitchObservation.Replacement:
                await SaveActivatedAsync(run, "Replacement topology verified during explicit recovery.", ct);
                return;
            case GenerationSwitchObservation.Original:
                await SaveRecoveryRequiredAsync(run, "Original topology is present, but an earlier alias request may still be executing; engine-side quiescence is required.", ct);
                throw new InvalidOperationException("Activation remains unresolved while the original aliases are present. Confirm engine quiescence and inspect manual recovery state before retrying.");
            default:
                await SaveRecoveryRequiredAsync(run, "Recovery observed mixed or incompatible alias topology.", ct);
                throw new InvalidOperationException("Activation remains unresolved; preserve the write barrier and inspect aliases.");
        }
    }

    private void ValidateFixtureGate(FixtureActivationConfirmations confirmations)
    {
        if (!developmentEnvironment
            || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || !uri.IsLoopback
            || uri.Scheme is not ("http" or "https")
            || !confirmations.FixtureOnly
            || !confirmations.WritersStopped
            || !confirmations.PublicationDrained
            || !confirmations.IntegrityReviewed)
        {
            throw new InvalidOperationException("Fixture activation requires Development, a loopback engine, and all explicit offline confirmations.");
        }
    }

    private async Task<RebuildRun> ReadRebuildAsync(Guid id, CancellationToken ct)
    {
        var json = await state.RebuildStatusAsync(id, ct) ?? throw new InvalidOperationException("Unknown reconstruction run.");
        return JsonSerializer.Deserialize<RebuildRun>(json) ?? throw new InvalidDataException("Invalid reconstruction state.");
    }

    private static void EnsureFixtureRebuild(RebuildRun rebuild, Guid rebuildId)
    {
        if (rebuild.Id != rebuildId.ToString("N")
            || rebuild.Phase != "Validated"
            || rebuild.ValidationResult != "Passed"
            || rebuild.SourceKind != "Fixture"
            || string.IsNullOrWhiteSpace(rebuild.ClusterIdentity)
            || string.IsNullOrWhiteSpace(rebuild.OriginalIndex)
            || string.IsNullOrWhiteSpace(rebuild.OriginalIndexUuid)
            || string.IsNullOrWhiteSpace(rebuild.TargetIndexUuid)
            || !FileReconstructionFeed.IsValidDigest(rebuild.Digest))
        {
            throw new InvalidOperationException("Only a validated fixture reconstruction with persisted physical identities can be activated.");
        }
    }

    private async Task ValidatePreSwitchStateAsync(
        RebuildRun rebuild,
        SearchGenerationIdentity original,
        SearchGenerationIdentity replacement,
        FileReconstructionFeed feed,
        CancellationToken ct)
    {
        await VerifyEngineIdentitiesAsync(
            rebuild.ClusterIdentity!,
            original,
            replacement,
            ct);
        await manager.ValidateGenerationAliasesAsync(original, read, write, ct);
        await manager.ValidateGenerationAliasesAsync(replacement, rebuild.TemporaryReadAlias, rebuild.TemporaryWriteAlias, ct);
        await ValidateSnapshotAsync(replacement.Name, rebuild.TemporaryReadAlias, feed, rebuild, ct);
        await VerifyEngineIdentitiesAsync(rebuild.ClusterIdentity!, original, replacement, ct);
        await manager.ValidateGenerationAliasesAsync(original, read, write, ct);
        await manager.ValidateGenerationAliasesAsync(replacement, rebuild.TemporaryReadAlias, rebuild.TemporaryWriteAlias, ct);
    }

    private async Task VerifyEngineIdentitiesAsync(
        string clusterIdentity,
        SearchGenerationIdentity original,
        SearchGenerationIdentity replacement,
        CancellationToken ct)
    {
        if (await manager.GetClusterIdentityAsync(ct) != clusterIdentity
            || await manager.GetGenerationIdentityAsync(original.Name, ct) != original
            || await manager.GetGenerationIdentityAsync(replacement.Name, ct) != replacement)
        {
            throw new InvalidOperationException("Search cluster or physical generation identity changed since reconstruction.");
        }
    }

    private async Task ValidateSnapshotAsync(
        string target,
        string readAlias,
        FileReconstructionFeed feed,
        RebuildRun rebuild,
        CancellationToken ct)
    {
        await PostAsync($"/{target}/_refresh", null, ct);
        // A replacement prepared by an earlier version holds the projection its own mapping supports.
        var generation = await manager.ValidateReadTargetAsync(readAlias, ct);
        var manifestById = feed.Manifest.ToDictionary(item => item.Id);
        var seen = 0;
        await foreach (var envelope in feed.EventsAsync(ct))
        {
            if (!IndexingValidation.TryValidate(envelope, out var item) || item is null
                || !manifestById.TryGetValue(item.RootDocumentId, out var manifest)
                || manifest.Revision != item.Revision
                || manifest.Deleted != (item.Operation == IndexingOperation.Delete))
            {
                throw new InvalidDataException("Activation snapshot is not canonical or manifest-consistent.");
            }

            var id = item.RootDocumentId.ToString(CultureInfo.InvariantCulture);
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/{target}/_doc/{id}");
            using var response = await transport.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidDataException("Replacement generation is missing a manifest document.");
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
            var source = JsonNode.Parse(document.RootElement.GetProperty("_source").GetRawText())
                ?? throw new InvalidDataException("Replacement document source is missing.");
            var expectedProjection = SearchIndexingRepository.BuildProjection(item, generation);
            if (!JsonNode.DeepEquals(source, expectedProjection))
            {
                throw new InvalidDataException("Replacement physical projection differs from the canonical snapshot event.");
            }

            var visible = item.Operation == IndexingOperation.Upsert ? 1 : 0;
            if (await CountByIdAsync(readAlias, id, ct) != visible)
            {
                throw new InvalidDataException("Replacement search visibility does not match the snapshot.");
            }
            seen++;
        }

        if (!feed.IsComplete || seen != rebuild.Expected || feed.Manifest.Count != rebuild.Expected
            || await CountAsync(target, ct) != rebuild.Expected
            || await CountAsync(readAlias, ct) != feed.Manifest.Count(item => !item.Deleted))
        {
            throw new InvalidDataException("Replacement generation is incomplete or not search-visible.");
        }
    }

    private async Task<JsonNode> PostAsync(string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (body is not null) { request.Content = JsonContent.Create(body); }
        using var response = await transport.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var result = JsonNode.Parse(await response.Content.ReadAsStreamAsync(ct))
            ?? throw new InvalidDataException("Search engine returned an empty response.");
        if ((int?)result["_shards"]?["failed"] != 0) { throw new InvalidDataException("Search engine shard operation was incomplete."); }
        return result;
    }

    private async Task<int> CountAsync(string alias, CancellationToken ct)
    {
        var result = await PostAsync($"/{alias}/_count", null, ct);
        var count = (long?)result["count"] ?? throw new InvalidDataException("Search engine count is missing.");
        return checked((int)count);
    }

    private async Task<int> CountByIdAsync(string alias, string id, CancellationToken ct)
    {
        var result = await PostAsync(
            $"/{alias}/_count",
            new { query = new { ids = new { values = new[] { id } } } },
            ct);
        var count = (long?)result["count"] ?? throw new InvalidDataException("Search engine count is missing.");
        return checked((int)count);
    }

    private async Task SaveActivatedAsync(ActivationRun run, string outcome, CancellationToken ct) =>
        await state.SaveActivationAsync(run with { Phase = "Activated", Outcome = outcome }, true, ct);

    private async Task SaveFailedAsync(ActivationRun run, string outcome, CancellationToken ct) =>
        await state.SaveActivationAsync(run with { Phase = "Failed", Outcome = outcome }, true, ct);

    private async Task SaveRecoveryRequiredAsync(ActivationRun run, string outcome, CancellationToken ct) =>
        await state.SaveActivationAsync(run with { Phase = "RecoveryRequired", Outcome = outcome }, false, ct);

    private void ValidateActivationIdentity(ActivationRun run, Guid id)
    {
        if (run.Id != id.ToString("N")
            || run.RebuildId != id.ToString("N")
            || run.Mode != "Fixture"
            || run.Provider != provider
            || run.EnvironmentId != _environmentId
            || run.ReadAlias != read
            || run.WriteAlias != write
            || run.AuthoritativeEvidenceEstablished
            || !run.WritersStopped || !run.PublicationDrained || !run.IntegrityReviewed)
        {
            throw new InvalidDataException("Activation state belongs to another configuration or lacks its fixture safety assertions.");
        }
    }
}
