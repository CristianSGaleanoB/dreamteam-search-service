using System.Text.Json;
using SearchService.Infrastructure.Reconstruction;

namespace SearchService.Infrastructure.Messaging;

public sealed partial class ValkeyIndexingStream : IActivationState
{
    public async Task<string?> RebuildStatusAsync(Guid run, CancellationToken ct) =>
        (string?)await (await DatabaseAsync(ct)).HashGetAsync(ControlKey("rebuilds"), run.ToString("N")).WaitAsync(ct);

    public async Task<bool> IsRebuildOwnerAsync(Guid run, CancellationToken ct) =>
        string.Equals((string?)await (await DatabaseAsync(ct)).StringGetAsync(ControlKey("rebuild-owner")).WaitAsync(ct),
            run.ToString("N"), StringComparison.Ordinal);

    internal async Task EnsureRebuildOwnerAsync(Guid run, CancellationToken ct)
    {
        if (!await IsRebuildOwnerAsync(run, ct))
        {
            throw new InvalidOperationException("Reconstruction ownership is no longer held.");
        }
    }

    internal async Task BeginRebuildAsync(RebuildRun run, CancellationToken ct)
    {
        const string Begin = """
            if redis.call('EXISTS', KEYS[1]) == 1
                or redis.call('EXISTS', KEYS[2]) == 1
                or redis.call('HEXISTS', KEYS[3], ARGV[1]) == 1 then return 0 end
            redis.call('HSET', KEYS[3], ARGV[1], ARGV[2])
            redis.call('SET', KEYS[1], ARGV[1])
            return 1
            """;
        var result = await (await DatabaseAsync(ct)).ScriptEvaluateAsync(Begin,
            [ControlKey("rebuild-owner"), ControlKey("activation-owner"), ControlKey("rebuilds")],
            [run.Id, JsonSerializer.Serialize(run)]).WaitAsync(ct);
        if ((long)result != 1) { throw new InvalidOperationException("Run already exists or reconstruction is busy."); }
    }

    internal async Task SaveRebuildAsync(RebuildRun run, bool release, CancellationToken ct)
    {
        const string Save = """
            if redis.call('GET', KEYS[1]) ~= ARGV[1] then return 0 end
            redis.call('HSET', KEYS[2], ARGV[1], ARGV[2])
            if ARGV[3] == 'yes' then redis.call('DEL', KEYS[1]) end
            return 1
            """;
        var result = await (await DatabaseAsync(ct)).ScriptEvaluateAsync(Save,
            [ControlKey("rebuild-owner"), ControlKey("rebuilds")], [run.Id, JsonSerializer.Serialize(run), release ? "yes" : "no"]).WaitAsync(ct);
        if ((long)result != 1) { throw new InvalidOperationException("Run ownership changed."); }
    }

    public async Task<string?> ActivationStatusAsync(Guid run, CancellationToken ct) =>
        (string?)await (await DatabaseAsync(ct)).HashGetAsync(ControlKey("activations"), run.ToString("N")).WaitAsync(ct);

    public async Task<bool> IsActivationOwnerAsync(Guid run, CancellationToken ct) =>
        string.Equals((string?)await (await DatabaseAsync(ct)).StringGetAsync(ControlKey("activation-owner")).WaitAsync(ct),
            run.ToString("N"), StringComparison.Ordinal);

    public async Task BeginActivationAsync(ActivationRun run, CancellationToken ct)
    {
        const string Begin = """
            if redis.call('EXISTS', KEYS[1]) == 1
                or redis.call('EXISTS', KEYS[2]) == 1
                or redis.call('HEXISTS', KEYS[3], ARGV[1]) == 1 then return 0 end
            redis.call('HSET', KEYS[3], ARGV[1], ARGV[2])
            redis.call('SET', KEYS[2], ARGV[1])
            return 1
            """;
        var result = await (await DatabaseAsync(ct)).ScriptEvaluateAsync(Begin,
            [ControlKey("rebuild-owner"), ControlKey("activation-owner"), ControlKey("activations")],
            [run.Id, JsonSerializer.Serialize(run)]).WaitAsync(ct);
        if ((long)result != 1) { throw new InvalidOperationException("Activation already exists or reconstruction/activation is busy."); }
    }

    public async Task SaveActivationAsync(ActivationRun run, bool release, CancellationToken ct)
    {
        const string Save = """
            if redis.call('GET', KEYS[1]) ~= ARGV[1] then return 0 end
            redis.call('HSET', KEYS[2], ARGV[1], ARGV[2])
            if ARGV[3] == 'yes' then redis.call('DEL', KEYS[1]) end
            return 1
            """;
        var result = await (await DatabaseAsync(ct)).ScriptEvaluateAsync(Save,
            [ControlKey("activation-owner"), ControlKey("activations")],
            [run.Id, JsonSerializer.Serialize(run), release ? "yes" : "no"]).WaitAsync(ct);
        if ((long)result != 1) { throw new InvalidOperationException("Activation ownership changed."); }
    }

    public async Task EnsureActivationOwnerAsync(Guid run, CancellationToken ct)
    {
        if (!await IsActivationOwnerAsync(run, ct))
        {
            throw new InvalidOperationException("Activation ownership is no longer held.");
        }
    }

    public async Task ClaimActivationRecoveryAsync(Guid run, CancellationToken ct)
    {
        const string Claim = """
            local owner = redis.call('GET', KEYS[1])
            if owner == ARGV[1] then return 1 end
            if owner or redis.call('EXISTS', KEYS[2]) == 1 then return 0 end
            local state = redis.call('HGET', KEYS[3], ARGV[1])
            if not state then return 0 end
            redis.call('SET', KEYS[1], ARGV[1])
            return 1
            """;
        var result = await (await DatabaseAsync(ct)).ScriptEvaluateAsync(Claim,
            [ControlKey("activation-owner"), ControlKey("rebuild-owner"), ControlKey("activations")],
            [run.ToString("N")]).WaitAsync(ct);
        if ((long)result != 1) { throw new InvalidOperationException("Activation recovery is blocked by another operation."); }
    }
}
