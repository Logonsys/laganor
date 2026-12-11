ARG DOTNET_TAG=11.0
ARG NODE_TAG=26-bookworm-slim

FROM --platform=$BUILDPLATFORM node:${NODE_TAG} AS web
WORKDIR /src/src/Laganor.Web
COPY src/Laganor.Web/package.json src/Laganor.Web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY src/Laganor.Web/ ./
RUN node scripts/build.mjs

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:${DOTNET_TAG} AS build
ARG TARGETARCH
ARG VERSION_SUFFIX=
WORKDIR /src
COPY . .
COPY --from=web /src/src/Laganor.Web/dist src/Laganor.Web/dist
RUN dotnet publish src/Laganor.Server/Laganor.Server.csproj -c Release -a "$TARGETARCH" --self-contained false \
        -p:LaganorSkipWebBuild=true ${VERSION_SUFFIX:+-p:VersionSuffix=$VERSION_SUFFIX} -o /out/server \
 && dotnet publish src/Laganor.Cli/Laganor.Cli.csproj -c Release -a "$TARGETARCH" --self-contained false \
        ${VERSION_SUFFIX:+-p:VersionSuffix=$VERSION_SUFFIX} -o /out/cli \
 && rm -f /out/server/*.pdb /out/cli/*.pdb

FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_TAG} AS runtime
ARG POSTGRESQL_CLIENT=19
ARG VERSION=0.0.0
ARG REVISION=unknown
LABEL org.opencontainers.image.title="Laganor" \
      org.opencontainers.image.description="Laganor by Logonsys: database backup service for PostgreSQL, SQL Server, MySQL and MariaDB" \
      org.opencontainers.image.vendor="Logonsys" \
      org.opencontainers.image.licenses="AGPL-3.0-only" \
      org.opencontainers.image.source="https://github.com/logonsys/laganor" \
      org.opencontainers.image.url="https://laganor.com" \
      org.opencontainers.image.documentation="https://laganor.com/docs" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.revision="${REVISION}"
RUN set -eux; \
    export DEBIAN_FRONTEND=noninteractive; \
    apt-get update; \
    apt-get install -y --no-install-recommends ca-certificates curl gnupg; \
    install -d /usr/share/postgresql-common/pgdg; \
    curl -fsSL https://www.postgresql.org/media/keys/ACCC4CF8.asc -o /usr/share/postgresql-common/pgdg/apt.postgresql.org.asc; \
    . /etc/os-release; \
    echo "deb [signed-by=/usr/share/postgresql-common/pgdg/apt.postgresql.org.asc] https://apt.postgresql.org/pub/repos/apt ${VERSION_CODENAME}-pgdg main" > /etc/apt/sources.list.d/pgdg.list; \
    apt-get update; \
    apt-get install -y --no-install-recommends "postgresql-client-${POSTGRESQL_CLIENT}"; \
    apt-get purge -y --auto-remove gnupg; \
    rm -rf /var/lib/apt/lists/*; \
    groupadd --system --gid 10001 laganor; \
    useradd --system --uid 10001 --gid laganor --home-dir /var/lib/laganor --no-create-home --shell /usr/sbin/nologin laganor; \
    install -d -o laganor -g laganor -m 0750 /var/lib/laganor
COPY --from=build /out/server /opt/laganor/server
COPY --from=build /out/cli /opt/laganor/cli
RUN ln -s /opt/laganor/server/laganord /usr/local/bin/laganord \
 && ln -s /opt/laganor/cli/laganor /usr/local/bin/laganor
ENV LAGANOR_HOME=/var/lib/laganor \
    LAGANOR_SERVER__LISTEN__0=0.0.0.0:8443 \
    LAGANOR_HEALTH_URL=https://127.0.0.1:8443/healthz \
    DOTNET_gcServer=0
USER 10001:10001
VOLUME ["/var/lib/laganor"]
EXPOSE 8443
HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --retries=3 \
    CMD curl --fail --silent --show-error --insecure --max-time 4 "$LAGANOR_HEALTH_URL" > /dev/null || exit 1
ENTRYPOINT ["laganord"]
