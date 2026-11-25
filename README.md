# Search Service

Search Service is the foundation for the document search microservice in the **Dream Team Software Development 6 Capstone**. The project incrementally extracts search capabilities from [Paperless-ngx](https://github.com/paperless-ngx/paperless-ngx) into an independently deployable **ASP.NET Core (.NET 10)** service. Elasticsearch is the default search engine; OpenSearch can be selected through configuration.

> **Current status:** US-032 provides engine connectivity and readiness checks. US-033 adds Elasticsearch and OpenSearch index preparation and validation. US-034 applies canonical indexing operations directly; event consumption, query execution, and ACL integration are not yet implemented.

## Search engine connection

The `SearchEngine` configuration section selects one engine per service instance. The HTTP transport is shared by future indexing and query adapters; it does not create or delete indices.

The local Elasticsearch and OpenSearch images install the ICU analysis plugin for Unicode normalization. Every engine node used for index preparation must have the matching `analysis-icu` plugin installed. Index generation preparation creates a new empty index or validates an existing one; it does not populate documents or switch aliases.

The index accepts the proposed canonical SearchDocument field names and retains the original snapshot in `_source`. Canonical numeric and text fields also populate the legacy-compatible physical fields used for lookup and numeric ordering. Null, empty, and missing values remain distinct in `_source`; engine `exists` queries alone do not distinguish all of them. The SearchDocument schema and query integration are still proposals, and future indexing and query adapters must honor the physical mapping. Schema, analyzer, and language versions are recorded in mapping metadata. Use a new index generation when these definitions change. A future vector mapping can be added in a new generation; lexical search does not require embeddings.

To initialize OpenSearch locally, first start its image, then run the initializer without the Elasticsearch dependency:

```sh
docker compose -f compose.search-engines.yaml --profile opensearch up -d --build opensearch
docker compose -f compose.search-engines.yaml --profile index-init run --rm --no-deps -e SearchEngine__Provider=OpenSearch -e SearchEngine__Endpoint=http://opensearch:9200 search-index-init
```

Wait for OpenSearch to accept requests before running the initializer. To prepare a separate generation without publishing or moving aliases, set `SearchIndex__Name` to the new name and run the application with `--prepare-search-index`. `--initialize-search-index` creates or validates the configured index and publishes aliases. Neither command populates a new generation or switches existing aliases.

Before creating a generation or either hidden role index, the initializer calls `POST /_index_template/_simulate_index/{index}` and reads `GET /_template`, `GET /_index_template`, and `GET /_component_template`. Elasticsearch 8.19 and OpenSearch 2.19 simulate composable templates and their components. Their simulation returns an empty object when no composable template matches, even when legacy templates may match. The initializer therefore checks legacy templates separately and conservatively inspects every matching composable template and its referenced components. Any alias in a matching template is rejected, including aliases in lower-priority templates or templates that may not apply to a hidden index. Existing indices are validated without this preflight.

The initialization role needs cluster privileges to simulate and read index and component templates as well as its existing index, health and alias permissions. Elasticsearch 8.19 requires `manage_index_templates` for simulation, which also permits template changes, so protect the initializer credentials and restrict their use. OpenSearch Security requires the corresponding simulation and read actions, including `indices:admin/index_template/simulate_index`, `indices:admin/index_template/get`, `indices:admin/template/get`, and `cluster:admin/component_template/get`; verify the effective role against the deployment. Denied access, unavailable APIs, invalid responses, missing referenced components and response-size limits stop creation. To diagnose a rejection, an authorized operator can run the four requests above for the exact index name and inspect matching patterns, component references and alias definitions. Check the legacy templates even when simulation is empty. Inspect `GET /_alias/{alias}` and `GET /{index}` for any existing target before retrying. Resolve the template conflict or permissions through the cluster's normal change process, then rerun the same bootstrap command. The initializer never edits templates or deletes a generation.

Simulation and template inspection are separate requests from index creation. A concurrent template change can therefore attach an alias after the checks. A supported deployment must dedicate a controlled namespace for generation names and both `.paperless-search-role-*` indices, restrict changes to all matching legacy, composable and component templates, and coordinate those changes outside bootstrap. The operator must keep the applicable definitions stable from preflight through creation. A shared cluster whose administrators can independently change matching templates during bootstrap is unsupported until this control is established.
### Applying indexing operations

`IIndexingOperation` accepts a canonical UPSERT or DELETE envelope and returns `Applied`, `Duplicate`, `Stale`, `Invalid`, `Conflict`, `RetryableFailure`, `TerminalFailure`, or `IncompatibleDestination`. It validates the embedded contract schemas and cross-field invariants before contacting the engine. The configured write alias stores one record per root ID; optimistic concurrency ensures that simultaneous operations cannot overwrite a newer revision. An identical redelivery includes the same event ID and full envelope content. A different event or content at the same revision is a conflict. Network timeouts and HTTP 408, 429, or 5xx responses are retryable; other engine errors are terminal. An uncertain acknowledgement is safe to retry with the same event.

Deletes persist a marker and its revision in the index, rather than physically deleting the record. The read alias filters these markers from searches and counts; callers must search through that alias. Engine document GET APIs and direct access to physical indices do not enforce this search filter and are not public read interfaces. An acknowledged write is not necessarily searchable immediately; tests explicitly refresh before asserting visibility.

Before reading or writing a document, the operation validates that the configured write alias has a single write target with the complete compatible v2 definition. A missing or incompatible target returns `IncompatibleDestination` without writing. An unavailable engine returns a retryable failure. Fresh installations can initialize v2 using the documented bootstrap commands. Existing v1 installations must prepare a separate v2 generation and coordinate population and cutover; initialization does not migrate documents or preserve markers across generations. The operation checks the target again before writing, but an alias can change after that check. Operators must pause and drain all indexing operations before moving the write alias and preserve revision and deletion-marker state throughout cutover.

Schema version 2 adds marker fields and a filtered read alias. The default physical index is `paperless-search-v2-000001`. Existing version 1 indices and their aliases are not changed automatically: initialize a separate generation and preserve deletion markers during any future rebuild or cutover. Removing those markers or switching to an unpopulated generation can allow an old event to recreate a deleted document. Before moving the write alias, pause writes or use a verified cutover protocol that coordinates all in-flight operations; sequence numbers are specific to each physical index. Population, reconciliation, and cutover are subsequent work.

Initialization publishes the read and write aliases together with internal guard aliases in one engine alias update. Guards bind each public alias to both its generation and its read or write role. Two hidden internal role indices store these guards; initialization needs permission to create them and manage their aliases. Each guard has a single write index, so competing initializers that share an alias cannot publish different generations or reverse alias roles. If the initializer is interrupted before or after publication, rerun it with the same index and aliases: it checks the existing state before completing. Initializers do not delete or replace existing indices. Direct alias changes outside this initializer do not participate in this protection. Future generation switching must move the generation guard aliases in the same atomic update while retaining the role guards; this is outside US-033.

For local development on one Docker daemon, initialize Elasticsearch with:

```powershell
docker compose -f compose.search-engines.yaml --profile elasticsearch --profile index-init up -d --build search-index-init
$indexExitCode = docker wait paperless-search-index-initializer
docker logs paperless-search-index-initializer
if ($indexExitCode -ne "0") { throw "Search index initialization failed (exit code $indexExitCode)." }
```

On Linux and macOS with Docker Compose, run the same initializer with:

```sh
docker compose -f compose.search-engines.yaml --profile elasticsearch --profile index-init up -d --build search-index-init || exit 1
index_exit_code=$(docker wait paperless-search-index-initializer) || exit 1
docker logs paperless-search-index-initializer
[ "$index_exit_code" = "0" ] || exit 1
```

The initializer exits after completion. Its fixed container name prevents another container with that same name from running on the same Docker daemon. The engine coordinates alias publication across Docker daemons using the same cluster. Direct engine operations can bypass this protection. An exit code of `0` indicates successful initialization. Set `SEARCH_INDEX_NAME`, `SEARCH_READ_ALIAS`, and `SEARCH_WRITE_ALIAS` to override the default names. Set `SearchIndex__Language` to the language configured in Paperless before starting Compose (for example, `es` or `en`); if omitted, stemming is disabled, which differs from a default Paperless installation that derives English from its OCR language. Check Paperless `PAPERLESS_SEARCH_LANGUAGE` and `PAPERLESS_OCR_LANGUAGE` and configure the equivalent language explicitly. Unsupported languages, including Greek and Tamil, fail explicitly. Changing the language requires a new index generation; an existing generation with different settings is rejected.

| Environment variable | Meaning |
| --- | --- |
| `SearchEngine__Provider` | `Elasticsearch` (default) or `OpenSearch`. |
| `SearchEngine__Endpoint` | Required absolute HTTP(S) endpoint; no credentials, query or fragment in the URL. |
| `SearchEngine__Username` / `SearchEngine__Password` | Optional Basic authentication pair; inject both through a secret provider or environment. |
| `SearchEngine__ApiKey` | Alternative API key; cannot be combined with Basic credentials. |
| `SearchEngine__TimeoutSeconds` | Request deadline, 1–300 seconds; default 10. |
| `SearchEngine__MaxResponseBytes` | Maximum buffered response, 1–16,777,216 bytes; default 1 MiB. |

Outside the `Development` environment, HTTPS and credentials are required. Credentials always require HTTPS, including in development. TLS uses the operating system trust store; install the engine CA in the runtime trust store before starting the service. Never disable certificate validation or commit credentials. Requests cannot be redirected to a different origin; unsuccessful response bodies are discarded to avoid leaking engine diagnostics. The caller owns and must dispose the returned response.

`GET /health` and `GET /health/live` check that the process is running. `GET /health/ready` checks the configured engine and responds with 503 when the engine is unavailable, returns an error, times out, or does not match the selected provider. A healthy engine is not proof that an index exists or is ready.

The host validates the effective settings before serving requests. A missing section, missing endpoint, unsupported provider, or invalid credential configuration prevents startup. When the endpoint and security settings are valid, omitting `Provider` selects Elasticsearch. Startup validation does not contact the engine. A temporary outage affects readiness while the configured host continues serving liveness.

### Local development (PowerShell)

The compose file uses temporary, unauthenticated engines bound to localhost for development only. Never use this configuration in production. Docker downloads the engine images on first use.

```powershell
docker compose -f compose.search-engines.yaml --profile elasticsearch --profile api up -d --build
curl.exe http://localhost:18082/health/live
curl.exe http://localhost:18082/health/ready
```

For OpenSearch, set these variables before starting the `opensearch` and `api` profiles:

```powershell
$env:SEARCH_PROVIDER = 'OpenSearch'
$env:SEARCH_ENDPOINT = 'http://opensearch:9200'
docker compose -f compose.search-engines.yaml --profile opensearch --profile api up -d --build
```

Allow time for the engine to initialize; readiness returns 503 until it is available. To run the real-engine tests against the host ports while both engine profiles are running:

```powershell
$env:SEARCH_TEST_ELASTICSEARCH = 'http://127.0.0.1:19200/'
$env:SEARCH_TEST_OPENSEARCH = 'http://127.0.0.1:19201/'
dotnet test SearchService.slnx -c Release --filter FullyQualifiedName~SearchEngineLiveIntegrationTests
```

To exercise the shared canonical projection scenarios against both engines with the ICU plugin, run:

```powershell
$env:US033_TEST_ELASTICSEARCH = 'http://127.0.0.1:19200/'
$env:US033_TEST_OPENSEARCH = 'http://127.0.0.1:19201/'
dotnet test SearchService.slnx -c Release --filter FullyQualifiedName~SearchIndexProviderCompatibilityTests
dotnet test SearchService.slnx -c Release --filter FullyQualifiedName~SearchIndexLiveTests
$env:US033_TEST_ELASTICSEARCH = $env:US033_TEST_OPENSEARCH
$env:US033_TEST_PROVIDER = 'OpenSearch'
dotnet test SearchService.slnx -c Release --filter FullyQualifiedName~SearchIndexLiveTests
Remove-Item Env:US033_TEST_ELASTICSEARCH, Env:US033_TEST_OPENSEARCH, Env:US033_TEST_PROVIDER
```

These tests use temporary index names and clean them up. The analyzer fixtures compare representative behavior with Paperless, not every possible language or token. Unset variables cause the corresponding live tests to be reported as skipped. These local tests do not establish production TLS or authentication readiness.

For US-034 indexing operations against both engines:

```powershell
$env:US034_TEST_ELASTICSEARCH = 'http://127.0.0.1:19200/'
$env:US034_TEST_OPENSEARCH = 'http://127.0.0.1:19201/'
dotnet test SearchService.slnx -c Release --filter FullyQualifiedName~Indexing
Remove-Item Env:US034_TEST_ELASTICSEARCH, Env:US034_TEST_OPENSEARCH
```

### Verify secure connectivity (PowerShell)

Use an authorized test engine with Basic authentication enforced on `GET /`, a certificate valid for the endpoint hostname, and a chain already trusted by the test process. Use a dedicated test account permitted to read engine identity and to attempt one incorrect password. The development Compose profiles use plaintext HTTP. In a fresh PowerShell session, select the provider and supply the test credentials at the prompt:

```powershell
$env:SEARCH_TEST_SECURE_PROVIDER = 'Elasticsearch'  # Use OpenSearch for an OpenSearch test engine.
$env:SEARCH_TEST_SECURE_ENDPOINT = Read-Host 'HTTPS URL of the test engine'
$credential = Get-Credential
try {
    $env:SEARCH_TEST_SECURE_USERNAME = $credential.UserName
    $env:SEARCH_TEST_SECURE_PASSWORD = $credential.GetNetworkCredential().Password
    dotnet test SearchService.slnx -c Release --filter FullyQualifiedName~Trusted_tls_engine_accepts_valid_credentials_and_rejects_invalid_credentials
} finally {
    Remove-Item Env:SEARCH_TEST_SECURE_USERNAME, Env:SEARCH_TEST_SECURE_PASSWORD, Env:SEARCH_TEST_SECURE_PROVIDER, Env:SEARCH_TEST_SECURE_ENDPOINT -ErrorAction SilentlyContinue
    Remove-Variable credential
}
```

The test starts a Production host for each credential pair and checks readiness against the same engine. It expects HTTP 200 with the supplied password and 503 with a generated incorrect password. An unset endpoint skips the test. To verify the other TLS and configuration cases independently, run:

```powershell
dotnet test SearchService.slnx -c Release --filter FullyQualifiedName~Readiness_rejects_an_untrusted_tls_certificate
dotnet test SearchService.slnx -c Release --filter FullyQualifiedName~Production_rejects_unsecured_or_unauthenticated_connections
```

The first test requires permission to listen on loopback. It serves an ephemeral self-signed certificate and expects readiness 503 with zero HTTP requests reaching the handler. The second runs the Production options validator in memory and checks rejection of plaintext HTTP.

## Architecture

The project follows a lightweight Clean Architecture approach with explicit dependencies:

- **SearchService.Api:** HTTP entry point, Controllers, application startup, health checks, and dependency injection composition root.
- **SearchService.Application:** Future search and indexing use cases and their abstractions.
- **SearchService.Domain:** Future search-domain concepts and rules, independent of external frameworks.
- **SearchService.Infrastructure:** Search engine connectivity and future indexing, query, and messaging adapters.

### Project Dependencies Summary

- **SearchService.Api:** depends on SearchService.Application and SearchService.Infrastructure.
- **SearchService.Application:** depends on SearchService.Domain.
- **SearchService.Domain:** has no project references.
- **SearchService.Infrastructure:** depends on SearchService.Application and SearchService.Domain.

The API references Application and Infrastructure; Application references Domain; Infrastructure references Application and Domain. Domain has no project references. Some directories are deliberately empty and are retained using `.gitkeep` files; they reserve responsibility boundaries rather than providing functionality.

### Integration boundaries (ADR US-011)

**Paperless-ngx remains authoritative** for documents, OCR-derived content, metadata, users, groups, and final document authorization. The Search Service will own search-specific indexing and query execution, but it will **not** access Paperless's database directly or decide final document permissions.

Planned integration paths:

1. **Queries:** Paperless API → Search Anti-Corruption Layer (ACL) → Search Service via synchronous REST → selected search engine. Search returns document candidates; Paperless applies final permission filtering and returns documents.
2. **Index updates:** Paperless projects document changes into a Search-specific representation and propagates UPSERT/DELETE asynchronously to Search Service, which updates its index.

The [proposed contract drafts](docs/interfaces/search/README.md) describe query and event interfaces for review. Neither path is implemented; the asynchronous transport remains undecided.

## Repository structure

```text
search-service/
├── .editorconfig
├── .dockerignore
├── .gitignore
├── .gitlab-ci.yml
├── Directory.Build.props
├── Directory.Packages.props
├── global.json
├── SearchService.slnx
├── Dockerfile
├── README.md
├── docs/interfaces/search/  # Proposed Search contracts and examples
├── src/
│   ├── SearchService.Api/
│   │   ├── Controllers/
│   │   ├── Extensions/
│   │   ├── Properties/launchSettings.json
│   │   ├── Program.cs
│   │   ├── appsettings.json
│   │   └── appsettings.Development.json
│   ├── SearchService.Application/
│   │   ├── Abstractions/
│   │   ├── Search/
│   │   └── Indexing/
│   ├── SearchService.Domain/
│   │   ├── Models/
│   │   └── ValueObjects/
│   └── SearchService.Infrastructure/
│       ├── SearchEngine/
│       ├── Messaging/
│       └── DependencyInjection/
└── tests/
    └── SearchService.Api.Tests/
        ├── Contracts/
        └── HealthEndpointTests.cs
```

Each project under `src/` and `tests/` has its own `.csproj`. The solution includes **four production projects and one test project**.

## Prerequisites

- **.NET 10 SDK** (see `global.json` for the SDK selection policy).
- **Docker** to build and run the container.
- Git for repository workflows.

Local startup and liveness require valid configuration. Successful readiness and the opt-in provider tests also require a reachable engine.

Verify the SDK:

```bash
dotnet --version
dotnet --list-sdks
```

## Run locally

From the repository root:

```bash
dotnet restore SearchService.slnx
dotnet build SearchService.slnx -c Release --no-restore
dotnet run --project src/SearchService.Api --launch-profile http
```

The `http` development launch profile listens at `http://localhost:8080`.

From a second terminal:

```bash
curl -i http://localhost:8080/health
```

Expected result: HTTP **200 OK**, with the plain-text body `Healthy`. A request to `/` may return **404 Not Found** because no root endpoint is defined.

## Run with Docker

Build from the repository root:

```bash
docker build -t search-service:dev .
```

Run the image using host port **8082** and container port **8080**:

```bash
docker run -d --name search-service -p 8082:8080 -e ASPNETCORE_ENVIRONMENT=Development -e SearchEngine__Endpoint=http://host.docker.internal:19200 search-service:dev
docker ps --filter name=search-service
docker logs search-service
curl -i http://localhost:8082/health
```

Expected health response: HTTP **200 OK**, body `Healthy`.

Stop and remove the container:

```bash
docker stop search-service
docker rm search-service
```

The Dockerfile uses an SDK build stage and a smaller ASP.NET Core runtime stage. The final container runs as the non-root `app` user.

## Configuration

ASP.NET Core loads the standard `appsettings.json` and environment-specific configuration (for example, `appsettings.Development.json`). Environment variables can override settings.

| Setting                      | Purpose                              | Example                     |
| ---------------------------- | ------------------------------------ | --------------------------- |
| `ASPNETCORE_ENVIRONMENT`     | Runtime environment                  | `Development`, `Production` |
| `ASPNETCORE_HTTP_PORTS`      | HTTP listening port (used in Docker) | `8080`                      |
| `Logging__LogLevel__Default` | Override the default log level       | `Information`               |

The development launch profile configures `ASPNETCORE_ENVIRONMENT=Development` and `http://localhost:8080`. Development settings supply `http://localhost:9200` for the engine. The Docker image defaults to Production and port 8080. Supply an HTTPS engine endpoint and credentials when running in Production.

## Health endpoint

| Method | Path | Healthy response | Dependency |
| --- | --- | --- | --- |
| GET | `/health`, `/health/live` | 200 Healthy | Process only |
| GET | `/health/ready` | 200 Healthy | Selected engine connectivity and identity |

Readiness does not verify that an index has been initialized.

## Tests and quality checks

The test project uses **xUnit** and `Microsoft.AspNetCore.Mvc.Testing` / `WebApplicationFactory` to exercise the health endpoint in memory. Contract tests validate the proposed schemas and examples; they do not test a working search service. See the [contract README](docs/interfaces/search/README.md) for validation commands and current review limitations.

```bash
dotnet restore SearchService.slnx
dotnet build SearchService.slnx -c Release --no-restore
dotnet test SearchService.slnx -c Release --no-restore
dotnet format SearchService.slnx --verify-no-changes --no-restore
```

Formatting rules are defined in `.editorconfig`, common build settings in `Directory.Build.props`, and central NuGet package versions in `Directory.Packages.props`. Tests run without OpenSearch or Paperless.

## GitLab CI

The root `.gitlab-ci.yml` runs four sequential stages:

| Stage     | Verification                                            |
| --------- | ------------------------------------------------------- |
| `restore` | Restore NuGet dependencies                              |
| `build`   | Compile the solution in Release and verify formatting   |
| `test`    | Execute xUnit tests                                     |
| `docker`  | Build and inspect a Docker image using Docker-in-Docker |

The current workflow supports push pipelines for `main`, `sprint-N` branches, and `feature/*` branches, as well as merge request pipelines. Push pipelines are suppressed when an MR pipeline should take precedence to avoid duplicates.

The Docker job tags the image using the short commit SHA (for example, `search-service:<short-sha>`) but **does not push it to a container registry or deploy it**. Running Docker-in-Docker requires a compatible GitLab Runner; CI success does not imply the container was deployed.

## Development workflow

The intended team branch model for subsequent features is:

```text
main → sprint-N → feature/USXXX-description
```

Keep new implementation aligned with the responsibility boundaries above. Add interfaces, concrete adapters, and extra test projects when a real use case needs them rather than creating unused abstractions in advance. Record substantive architectural changes against **US-011** and in the team's `analysis-artifacts` repository.

## Roadmap / not yet implemented

- Search query endpoint and Paperless-compatible query translation.
- Approval and implementation of the proposed SearchDocument and UPSERT/DELETE contracts.
- Asynchronous indexing and full rebuild/recovery.
- Paperless Search ACL integration and authoritative permission filtering.
- Expanded search tests, observability, and deployment automation.

## References

- **US-017:** Initialize Search Microservice — foundation and infrastructure.
- **US-010:** Search Microservice Extraction Analysis — legacy behavior and extraction boundaries.
- **US-011:** ADR — Search Microservice Architecture and Integration Strategy.
- **Dream Team `analysis-artifacts`:** project decisions and architectural diagrams.
