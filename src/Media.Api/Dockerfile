FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Mabiz.Media.sln Directory.Build.props ./
COPY src/Media.Api/Media.Api.csproj src/Media.Api/
COPY src/Media.Application/Media.Application.csproj src/Media.Application/
COPY src/Media.Domain/Media.Domain.csproj src/Media.Domain/
COPY src/Media.Infrastructure/Media.Infrastructure.csproj src/Media.Infrastructure/
RUN dotnet restore src/Media.Api/Media.Api.csproj
COPY src/ src/
RUN dotnet publish src/Media.Api/Media.Api.csproj --configuration Release --no-restore --output /out /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0-bookworm-slim AS runtime
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_URLS=http://+:8080 \
    DOTNET_RUNNING_IN_CONTAINER=true
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg curl \
    && rm -rf /var/lib/apt/lists/* \
    && groupadd --system --gid 10001 media \
    && useradd --system --uid 10001 --gid media --home-dir /app --shell /usr/sbin/nologin media
WORKDIR /app
COPY --from=build --chown=media:media /out/ ./
USER 10001:10001
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 CMD curl --fail --silent http://127.0.0.1:8080/health/live || exit 1
ENTRYPOINT ["dotnet", "Media.Api.dll"]
