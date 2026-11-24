# Build stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build

WORKDIR /source

# Copy solution and shared build configuration.
COPY SearchService.slnx ./
COPY Directory.Build.props ./
COPY Directory.Packages.props ./
COPY global.json ./

# Copy project files before restoring dependencies.
COPY src/SearchService.Api/*.csproj src/SearchService.Api/
COPY src/SearchService.Application/*.csproj src/SearchService.Application/
COPY src/SearchService.Domain/*.csproj src/SearchService.Domain/
COPY src/SearchService.Infrastructure/*.csproj src/SearchService.Infrastructure/

# Restore only the executable project and its dependencies.
RUN dotnet restore src/SearchService.Api/SearchService.Api.csproj

# Copy application source.
COPY src/ src/
COPY docs/interfaces/search/*.schema.json docs/interfaces/search/

# Publish the application.
RUN dotnet publish src/SearchService.Api/SearchService.Api.csproj \
    -c Release \
    -o /app/publish \
    --no-restore \
    /p:UseAppHost=false

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime

WORKDIR /app

ENV ASPNETCORE_HTTP_PORTS=8080
ENV ASPNETCORE_ENVIRONMENT=Production

# Run as the non-root user provided by the .NET image.
USER $APP_UID

EXPOSE 8080

COPY --from=build /app/publish ./

ENTRYPOINT ["dotnet", "SearchService.Api.dll"]
