FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Mabiz.Media.sln Directory.Build.props ./
COPY src/Media.Worker/Media.Worker.csproj src/Media.Worker/
COPY src/Media.Application/Media.Application.csproj src/Media.Application/
COPY src/Media.Domain/Media.Domain.csproj src/Media.Domain/
COPY src/Media.Infrastructure/Media.Infrastructure.csproj src/Media.Infrastructure/
RUN dotnet restore src/Media.Worker/Media.Worker.csproj
COPY src/ src/
RUN dotnet publish src/Media.Worker/Media.Worker.csproj --configuration Release --no-restore --output /out /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/runtime:10.0-bookworm-slim AS runtime
ENV DOTNET_ENVIRONMENT=Production \
    DOTNET_RUNNING_IN_CONTAINER=true
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg \
    && rm -rf /var/lib/apt/lists/* \
    && groupadd --system --gid 10001 media \
    && useradd --system --uid 10001 --gid media --home-dir /app --shell /usr/sbin/nologin media
WORKDIR /app
COPY --from=build --chown=media:media /out/ ./
USER 10001:10001
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 CMD ["sh", "-c", "tr '\\0' ' ' </proc/1/cmdline | grep -q 'Media.Worker.dll'"]
ENTRYPOINT ["dotnet", "Media.Worker.dll"]
