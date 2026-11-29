namespace SearchService.Infrastructure.Reconstruction;

public static class ReconstructionSource
{
    public const string Fixture = "Fixture";

    /// <summary>A snapshot whose Paperless signature was verified.</summary>
    public const string Paperless = "Paperless";
}

/// <summary>What an operator asserts to activate a replacement, and what that assertion allows.</summary>
public interface IActivationApproval
{
    string Mode { get; }

    /// <summary>The only reconstruction source this approval can activate.</summary>
    string SourceKind { get; }

    void Require(bool developmentEnvironment, string endpoint);

    /// <summary>Records the mode and its assertions in the durable activation state.</summary>
    ActivationRun Stamp(ActivationRun run);

    bool Matches(ActivationRun run) => Stamp(run) == run;
}

public sealed record FixtureActivationConfirmations(
    bool FixtureOnly,
    bool WritersStopped,
    bool PublicationDrained,
    bool IntegrityReviewed) : IActivationApproval
{
    public string Mode => "Fixture";

    public string SourceKind => ReconstructionSource.Fixture;

    public void Require(bool developmentEnvironment, string endpoint)
    {
        if (!developmentEnvironment
            || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || !uri.IsLoopback
            || uri.Scheme is not ("http" or "https")
            || !FixtureOnly
            || !WritersStopped
            || !PublicationDrained
            || !IntegrityReviewed)
        {
            throw new InvalidOperationException("Fixture activation requires Development, a loopback engine, and all explicit offline confirmations.");
        }
    }

    public ActivationRun Stamp(ActivationRun run) => run with
    {
        Mode = Mode,
        WritersStopped = WritersStopped,
        PublicationDrained = PublicationDrained,
        IntegrityReviewed = IntegrityReviewed,
        AuthoritativeEvidenceEstablished = false,
        PublicationPaused = false,
    };
}

/// <summary>
/// Paperless writers keep running: its publication barrier holds newer events until after the switch.
/// Search cannot observe that barrier, so the operator confirms it.
/// </summary>
public sealed record AuthoritativeActivationConfirmations(
    bool PublicationPaused,
    bool IntegrityReviewed) : IActivationApproval
{
    public string Mode => "Authoritative";

    public string SourceKind => ReconstructionSource.Paperless;

    public void Require(bool developmentEnvironment, string endpoint)
    {
        if (!PublicationPaused || !IntegrityReviewed)
        {
            throw new InvalidOperationException("Authoritative activation requires a paused publication and a reviewed integrity state.");
        }
    }

    public ActivationRun Stamp(ActivationRun run) => run with
    {
        Mode = Mode,
        WritersStopped = false,
        PublicationDrained = false,
        IntegrityReviewed = IntegrityReviewed,
        AuthoritativeEvidenceEstablished = true,
        PublicationPaused = PublicationPaused,
    };
}

public static class ActivationApproval
{
    public static IActivationApproval Parse(IReadOnlyList<string> arguments) => arguments.ToArray() switch
    {
        ["--mode", "fixture", "--confirm-fixture-only", "--confirm-writers-stopped",
            "--confirm-publication-drained", "--confirm-integrity-reviewed"] =>
            new FixtureActivationConfirmations(true, true, true, true),
        ["--mode", "authoritative", "--confirm-publication-paused", "--confirm-integrity-reviewed"] =>
            new AuthoritativeActivationConfirmations(true, true),
        _ => throw new ArgumentException("An explicit mode with all of its activation confirmations is required."),
    };
}
