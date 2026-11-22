# Search Service

Search Service is the foundation for the document search microservice in the **Dream Team Software Development 6 Capstone**. The project incrementally extracts search capabilities from [Paperless-ngx](https://github.com/paperless-ngx/paperless-ngx) into an independently deployable **ASP.NET Core (.NET 10)** service. Elasticsearch is the default search engine; OpenSearch can be selected through configuration.

> **Current status:** US-032 provides engine connectivity and readiness checks. Index management, indexing, query execution, and the ACL integration are not yet implemented.

## Search engine connection

The `SearchEngine` configuration section selects one engine per service instance. The HTTP transport is shared by future indexing and query adapters; it does not create or delete indices.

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

Unset variables cause the corresponding live tests to be reported as skipped. These local tests do not establish production TLS or authentication readiness.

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

- Index mappings and index lifecycle.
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
