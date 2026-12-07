# Stage 1: Build React frontend
FROM node:22-alpine AS frontend
WORKDIR /app/client
COPY thelibrary.client/package.json thelibrary.client/package-lock.json ./
RUN npm ci
COPY thelibrary.client/ ./
RUN npm run build
RUN ls -la /app/client/dist/ && test -f /app/client/dist/index.html

# Stage 2: Build .NET backend
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS backend
WORKDIR /src
COPY TheLIbrary.Server/TheLIbrary.Server.csproj TheLIbrary.Server/
RUN dotnet restore TheLIbrary.Server/TheLIbrary.Server.csproj /p:SkipSpa=true
COPY TheLIbrary.Server/ TheLIbrary.Server/
# Swap the committed wwwroot for the freshly built client BEFORE publishing.
# MapStaticAssets serves from the endpoints manifest and the precompressed .gz/.br
# files that publish generates from wwwroot; copying dist over the publish output
# afterwards left those describing the old committed files, so browsers were sent a
# stale index.html.gz (or a wrong Content-Length) whenever wwwroot lagged the client.
RUN rm -rf TheLIbrary.Server/wwwroot
COPY --from=frontend /app/client/dist TheLIbrary.Server/wwwroot
RUN dotnet publish TheLIbrary.Server/TheLIbrary.Server.csproj -c Release -o /app/publish --no-restore /p:SkipSpa=true

# Stage 3: Runtime
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# IANA timezone database — needed so TimeZoneInfo.FindSystemTimeZoneById can resolve
# "America/Los_Angeles" (Google Books API quotas reset at midnight Pacific time, not
# UTC; GoogleBooksRateLimiter uses this to track the daily-exhaustion latch
# correctly). The app falls back to a fixed UTC-8 approximation if this is somehow
# missing, so it won't crash without it — but that's off by an hour for half the year
# (DST), so install it for real correctness.
RUN apt-get update && apt-get install -y --no-install-recommends tzdata \
    && rm -rf /var/lib/apt/lists/*

# Install Calibre so the reMarkable "Convert & send" path can run
# `ebook-convert` for non-EPUB/PDF sources (MOBI, AZW3, FB2, DOCX, …).
# Without this the container's `ebook-convert` shell-out fails with
# "No such file or directory" and the send button reports a conversion
# error every time.
#
# Two install paths:
#  • The Debian-packaged `calibre` (apt-get) — reliable, larger image,
#    pulls Qt/X11 deps even with --no-install-recommends.
#  • Calibre's official installer — latest version, similar dep footprint.
# Going with apt for reproducibility; the small version lag is fine for
# format conversion. If you need a slimmer image and don't use the
# reMarkable convert flow, drop this block and remove --build-arg below.
ARG INSTALL_CALIBRE=true
RUN if [ "$INSTALL_CALIBRE" = "true" ]; then \
        apt-get update \
        && apt-get install -y --no-install-recommends \
            calibre \
            libegl1 \
            libopengl0 \
            libxkbcommon0 \
            libxcb-cursor0 \
        && rm -rf /var/lib/apt/lists/* \
        && ebook-convert --version ; \
    fi

COPY --from=backend /app/publish .
RUN echo "=== /app contents ===" && ls -la /app/ && echo "=== /app/wwwroot ===" && ls -la /app/wwwroot/ && test -f /app/wwwroot/index.html

ENV ASPNETCORE_ENVIRONMENT=Production
ENV ASPNETCORE_HTTP_PORTS=5043
ENV ASPNETCORE_URLS=
EXPOSE 5043

ENTRYPOINT ["dotnet", "TheLIbrary.Server.dll"]
