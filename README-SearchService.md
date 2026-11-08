# Search Service

Search Service is the foundation for the document search microservice in the **Dream Team Software Development 6 Capstone**. The project incrementally extracts search capabilities from [Paperless-ngx](https://github.com/paperless-ngx/paperless-ngx) into an independently deployable **ASP.NET Core (.NET 10)** service, with **OpenSearch** as the planned search engine.

> **Current status — US-017 (initialization):** The service starts independently, exposes `GET /health`, has an xUnit integration test, builds as a Docker image, and has a GitLab CI pipeline.

## US020 contract baseline

Search now carries a local, versioned contract baseline under `contracts/`.
The green `SearchService.Contract.Tests` project validates strict asynchronous
UPSERT/DELETE projection events and synchronous candidate-query request and
response examples without a broker or search engine.

Projection events include identity, correlation, causation, idempotency, and
document-version fields. They contain searchable document data, including
OCR-derived UTF-8 text, but never document or archive binaries or content-encoding metadata. Query responses
return ordered candidate hits with score, rank, and highlights. **Paperless
remains the final authorization authority** and filters candidates before it
returns documents to a user.

`tests/SearchService.Behavior.Guide` is deliberately outside the solution and
currently RED because no query application boundary exists yet. It is the
implementation guide, not evidence that Search behavior has been delivered.
Read [contracts/README.md](contracts/README.md) for the contract details and
its isolated-CI test command.
## Architecture

The project follows a lightweight Clean Architecture approach with explicit dependencies:

- **SearchService.Api:** HTTP entry point, Controllers, application startup, health checks, and dependency injection composition root.
- **SearchService.Application:** Future search and indexing use cases and their abstractions.
- **SearchService.Domain:** Future search-domain concepts and rules, independent of external frameworks.
- **SearchService.Infrastructure:** Future OpenSearch and messaging adapters.

### Project Dependencies Summary

- **SearchService.Api:** depends on SearchService.Application and SearchService.Infrastructure.
- **SearchService.Application:** depends on SearchService.Domain.
- **SearchService.Domain:** depends on SearchService.Application and SearchService.Domain.
- **SearchService.Infrastructure:** has no project references (Core layer).

The API references Application and Infrastructure; Application references Domain; Infrastructure references Application and Domain. Domain has no project references. Some directories are deliberately empty and are retained using `.gitkeep` files; they reserve responsibility boundaries rather than providing functionality.

### Integration boundaries (ADR US-011)

**Paperless-ngx remains authoritative** for documents, OCR-derived content, metadata, users, groups, and final document authorization. The Search Service will own search-specific indexing and query execution, but it will **not** access Paperless's database directly or decide final document permissions.

Planned integration paths:

1. **Queries:** Paperless API → Search Anti-Corruption Layer (ACL) → Search Service via synchronous REST → OpenSearch. Search returns document candidates; Paperless applies final permission filtering and returns documents.
2. **Index updates:** Paperless projects document changes into a Search-specific representation and propagates UPSERT/DELETE asynchronously to Search Service, which updates OpenSearch.

The exact contracts, endpoints, mappings, and asynchronous transport are reserved for later stories. This repository currently implements neither path.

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
        └── HealthEndpointTests.cs
```

Each project under `src/` and `tests/` has its own `.csproj`. The solution includes **four production projects and one test project**.

## Prerequisites

- **.NET 10 SDK** (see `global.json` for the SDK selection policy).
- **Docker** to build and run the container.
- Git for repository workflows.

OpenSearch, Paperless-ngx, PostgreSQL, and a message broker are **not required** for initialization, local startup, health checks, or the current test suite.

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
docker run -d --name search-service -p 8082:8080 search-service:dev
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

The development launch profile configures `ASPNETCORE_ENVIRONMENT=Development` and `http://localhost:8080`. The Docker image defaults to Production and port 8080. **No OpenSearch URL, authentication secret, or messaging configuration is currently required.** Never commit credentials or real `.env` files.

## Health endpoint

| Method | Path      | Response               | External dependencies |
| ------ | --------- | ---------------------- | --------------------- |
| `GET`  | `/health` | `200 OK` and `Healthy` | None                  |

This is an **application liveness** check: it confirms the ASP.NET Core app is running, not that a future OpenSearch dependency is ready. Readiness/dependency checks may be added when external infrastructure is integrated.

## Tests and quality checks

The test project uses **xUnit** and `Microsoft.AspNetCore.Mvc.Testing` / `WebApplicationFactory` to exercise the HTTP endpoint in memory. The current scope includes one integration test verifying the health response, not a full search behavior test suite.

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

- OpenSearch client connection, index mappings, and index lifecycle.
- Search query endpoint and Paperless-compatible query translation.
- SearchDocument integration contract and UPSERT/DELETE operations.
- Asynchronous indexing and full rebuild/recovery.
- Paperless Search ACL integration and authoritative permission filtering.
- Expanded search tests, observability, and deployment automation.

## References

- **US-017:** Initialize Search Microservice — foundation and infrastructure.
- **US-010:** Search Microservice Extraction Analysis — legacy behavior and extraction boundaries.
- **US-011:** ADR — Search Microservice Architecture and Integration Strategy.
- **Dream Team `analysis-artifacts`:** project decisions and architectural diagrams.
