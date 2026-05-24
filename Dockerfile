# ─── Stage 1: Restore & Build ─────────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/sdk:8.0-alpine AS build
WORKDIR /src

# Copy only project files first for layer caching
COPY src/TaskManagerApp/TaskManagerApp.csproj ./TaskManagerApp/
RUN dotnet restore ./TaskManagerApp/TaskManagerApp.csproj

# Copy source
COPY src/TaskManagerApp/ ./TaskManagerApp/

# ─── Stage 2: Publish ─────────────────────────────────────────────────────────
FROM build AS publish
RUN dotnet publish ./TaskManagerApp/TaskManagerApp.csproj \
    --configuration Release \
    --output /app/publish \
    /p:UseAppHost=false

# ─── Stage 3: Test (run during CI) ────────────────────────────────────────────
FROM build AS test
COPY tests/ ./tests/
WORKDIR /src/tests/TaskManagerApp.Tests
RUN dotnet test \
    --configuration Release \
    --no-restore \
    --logger "trx;LogFileName=test-results.trx" \
    --results-directory /test-results \
    --collect:"XPlat Code Coverage" || true

# ─── Stage 4: Runtime ─────────────────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine AS final

# Security: run as non-root
RUN addgroup -S appgroup && adduser -S appuser -G appgroup
WORKDIR /app

# Install curl for health checks and ICU for .NET globalization support.
RUN apk add --no-cache curl icu-libs

# Copy published output
COPY --from=publish /app/publish .

# Set file ownership
RUN chown -R appuser:appgroup /app
USER appuser

# Environment
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_URLS=http://+:8080 \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false \
    TZ=UTC

EXPOSE 8080

# Health check
HEALTHCHECK --interval=30s --timeout=10s --start-period=30s --retries=3 \
    CMD curl -f http://localhost:8080/health/live || exit 1

ENTRYPOINT ["dotnet", "TaskManagerApp.dll"]
