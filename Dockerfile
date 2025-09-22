# File: Dockerfile (repo root)
# ---------- build ----------
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY ./TsqlLintX ./TsqlLintX
WORKDIR /src/TsqlLintX
RUN dotnet publish -c Release -r linux-x64 \
    -p:PublishSingleFile=true -p:SelfContained=true -p:PublishTrimmed=true \
    -o /out

# Install TSQLLint (pin version)
RUN dotnet tool install --tool-path /tools TSQLLint --version 1.16.0
ENV PATH="/tools:${PATH}"

# ---------- runtime base ----------
FROM mcr.microsoft.com/dotnet/runtime:8.0 AS runtime-base
WORKDIR /app
RUN adduser --disabled-password --gecos '' lint && chown -R lint:lint /app
USER lint

COPY --from=build /out /app
COPY ./config /app/config
COPY --from=build /tools /tools
ENV PATH="/tools:${PATH}"
VOLUME ["/out"]

# ---------- ci (no ENTRYPOINT) ----------
FROM runtime-base AS ci

# ---------- job (with ENTRYPOINT) ----------
FROM runtime-base AS job
ENTRYPOINT ["/app/TsqlLintX"]