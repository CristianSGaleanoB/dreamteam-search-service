using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace SearchService.Infrastructure.Messaging;

public sealed class IndexingConsumerOptions
{
    public const string Section = "IndexingConsumer";
    public bool Enabled { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; } = 6379;
    public string? Username { get; set; }
    public string? Password { get; set; }
    public bool Tls { get; set; } = true;
    public string? TlsHost { get; set; }
    public bool AllowInsecureLocal { get; set; }
    public string Stream { get; set; } = "search.indexing.v1";
    public string Group { get; set; } = "search-indexer";
    public string Consumer { get; set; } = "";
    public int MaximumAttempts { get; set; } = 5;
    public int InitialDelayMilliseconds { get; set; } = 5000;
    public int MaximumDelayMilliseconds { get; set; } = 60000;

    public int DelayForAttempt(int attempt) =>
        (int)Math.Min(MaximumDelayMilliseconds, InitialDelayMilliseconds * (1L << Math.Clamp(attempt - 1, 0, 30)));

    public int PollMilliseconds { get; set; } = 1000;
    public int ReclaimMilliseconds { get; set; } = 60000;
    public int BatchSize { get; set; } = 10;
    public int TimeoutMilliseconds { get; set; } = 5000;
    public int MaxPayloadBytes { get; set; } = 1048576;
}

public sealed class IndexingConsumerOptionsValidator(IHostEnvironment environment) : IValidateOptions<IndexingConsumerOptions>
{
    public ValidateOptionsResult Validate(string? name, IndexingConsumerOptions o)
    {
        if (!o.Enabled)
        {
            return ValidateOptionsResult.Success;
        }
        var errors = new List<string>();
        if (o.MaximumAttempts is < 1 or > 100 || o.InitialDelayMilliseconds is < 100 or > 3600000 ||
            o.MaximumDelayMilliseconds < o.InitialDelayMilliseconds || o.MaximumDelayMilliseconds > 3600000)
        {
            errors.Add("IndexingConsumer retry bounds are invalid.");
        }
        static bool SafeName(string s) => !string.IsNullOrWhiteSpace(s) && s.Length <= 200 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
        if (!SafeName(o.Stream) || !SafeName(o.Group) || !SafeName(o.Consumer))
        {
            errors.Add("IndexingConsumer stream, group and consumer must be nonempty safe names.");
        }
        if (string.IsNullOrWhiteSpace(o.Host) || o.Host.Length > 253 || o.Host.Any(char.IsWhiteSpace) || o.Host.Contains(',') || o.Port is < 1 or > 65535)
        {
            errors.Add("IndexingConsumer broker endpoint is invalid.");
        }
        if (o.PollMilliseconds is < 100 or > 60000 || o.ReclaimMilliseconds is < 1000 or > 86400000 || o.BatchSize is < 1 or > 100 || o.TimeoutMilliseconds is < 100 or > 60000 || o.MaxPayloadBytes is < 1 or > 16777216)
        {
            errors.Add("IndexingConsumer limits are invalid.");
        }
        if (o.Tls && (string.IsNullOrWhiteSpace(o.Username) || string.IsNullOrWhiteSpace(o.Password) || string.IsNullOrWhiteSpace(o.TlsHost)))
        {
            errors.Add("IndexingConsumer TLS requires username, password and TLS host.");
        }
        if (!o.Tls && (!environment.IsDevelopment() || !o.AllowInsecureLocal || o.Host is not ("localhost" or "127.0.0.1" or "::1") || !string.IsNullOrEmpty(o.Username) || !string.IsNullOrEmpty(o.Password)))
        {
            errors.Add("Insecure broker access requires explicit Development loopback without credentials.");
        }
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
