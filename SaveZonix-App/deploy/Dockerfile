# Multi-stage Dockerfile for SaveZonix (ASP.NET Core + FFmpeg + SQLite/MongoDB)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["Zonix.csproj", "./"]
RUN dotnet restore "Zonix.csproj"

COPY . .
RUN dotnet publish "Zonix.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

# Install FFmpeg & curl for 1080p remuxing and container healthchecks
RUN apt-get update && \
    apt-get install -y --no-install-recommends ffmpeg ca-certificates curl && \
    rm -rf /var/lib/apt/lists/* && \
    groupadd -r savezonix && useradd -r -g savezonix -m savezonix && \
    mkdir -p /app/data /app/Downloads && \
    chown -R savezonix:savezonix /app

COPY --from=build --chown=savezonix:savezonix /app/publish .

USER savezonix

ENV PORT=5000 \
    ASPNETCORE_URLS=http://0.0.0.0:5000 \
    SAVEZONIX_DATA_DIR=/app/data \
    SAVEZONIX_DOWNLOADS_DIR=/app/Downloads

EXPOSE 5000

HEALTHCHECK --interval=30s --timeout=5s --start-period=15s --retries=3 \
  CMD curl -fsS "http://127.0.0.1:${PORT}/api/system/health" || exit 1

ENTRYPOINT ["sh", "-c", "ASPNETCORE_URLS=http://0.0.0.0:${PORT:-5000} exec dotnet Zonix.dll"]
