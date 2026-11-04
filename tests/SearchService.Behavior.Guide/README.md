# Search behavior guide (US020)

This project is intentionally RED and excluded from `SearchService.slnx`. It
records the first service-level query expectations while Search has only a
health endpoint.

## Run it when the application boundary exists

```bash
dotnet test tests/SearchService.Behavior.Guide/SearchService.Behavior.Guide.csproj
```

The command currently fails at `SearchTestHarness.Create()` by design. The
future implementation must replace that harness with a thin adapter to the
real query application boundary; it must not make the guide pass with a fake
engine or a mocked HTTP endpoint.

The guide checks ranked candidate IDs, scores, ranks, highlights, and an empty
phrase-query result. It is deliberately storage-engine independent. Contract
validation and the existing health test remain green in the solution.
