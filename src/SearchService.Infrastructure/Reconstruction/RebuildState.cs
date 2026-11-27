using System.Text.Json;
using SearchService.Infrastructure.Reconstruction;

namespace SearchService.Infrastructure.Messaging;

public sealed partial class ValkeyIndexingStream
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
            if redis.call('EXISTS', KEYS[1]) == 1 or redis.call('HEXISTS', KEYS[2], ARGV[1]) == 1 then return 0 end
            redis.call('HSET', KEYS[2], ARGV[1], ARGV[2])
            redis.call('SET', KEYS[1], ARGV[1])
            return 1
            """;
        var result = await (await DatabaseAsync(ct)).ScriptEvaluateAsync(Begin,
            [ControlKey("rebuild-owner"), ControlKey("rebuilds")], [run.Id, JsonSerializer.Serialize(run)]).WaitAsync(ct);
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
}
