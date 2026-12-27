# syntax=docker/dockerfile:1.7
FROM mcr.microsoft.com/dotnet/sdk:11.0.101-alpine3.24@sha256:92a0af16d2c12d44bcbac29e985153764654e7242a42f3627cb5e03aa0a71a73 AS build
WORKDIR /src
COPY global.json Directory.Build.props PremiereCalendar.slnx ./
COPY PremiereCalendar/PremiereCalendar.csproj PremiereCalendar/
# The package cache lives outside the image (BuildKit cache mount), so a changed project file re-downloads only new
# packages. It never enters an image layer; publish mounts it again because --no-restore still reads the packages.
ENV NUGET_PACKAGES=/nuget-packages
RUN --mount=type=cache,id=premierecalendar-nuget,target=/nuget-packages,sharing=locked \
    dotnet restore PremiereCalendar/PremiereCalendar.csproj --nologo
COPY PremiereCalendar/ PremiereCalendar/
ARG VERSION=0.0.0-container
ARG SOURCE_REVISION=unknown
ARG BUILD_ID=container
ARG BUILD_TIME_UTC=unknown
RUN --mount=type=cache,id=premierecalendar-nuget,target=/nuget-packages,sharing=locked \
    dotnet publish PremiereCalendar/PremiereCalendar.csproj -c Release --no-restore -o /out \
    /p:Version="$VERSION" /p:InformationalVersion="$VERSION+$BUILD_ID" \
    /p:SourceRevisionId="$SOURCE_REVISION" /p:BuildId="$BUILD_ID" /p:BuildTimeUtc="$BUILD_TIME_UTC" \
    /p:UseAppHost=false \
    && test -s /out/wwwroot/_framework/blazor.web.js

FROM mcr.microsoft.com/dotnet/sdk:11.0.101-alpine3.24@sha256:92a0af16d2c12d44bcbac29e985153764654e7242a42f3627cb5e03aa0a71a73 AS development
WORKDIR /src
ENV Urls=http://0.0.0.0:8080 DOTNET_USE_POLLING_FILE_WATCHER=1
EXPOSE 8080
CMD ["dotnet", "watch", "--project", "PremiereCalendar/PremiereCalendar.csproj", "run", "--no-launch-profile"]

FROM mcr.microsoft.com/dotnet/aspnet:11.0.1-alpine3.24@sha256:2ed709f1f77e0d3fd033bbf28d8b183ad636e0fe7aae11eb6a58c78b5d5ea11c AS runtime
ARG VERSION=0.0.0-container
ARG SOURCE_REVISION=unknown
ARG BUILD_TIME_UTC=unknown
LABEL org.opencontainers.image.title="PremiereCalendar" \
      org.opencontainers.image.source="https://github.com/Belgian-Coder/PremiereCalendar" \
      org.opencontainers.image.version="$VERSION" \
      org.opencontainers.image.revision="$SOURCE_REVISION" \
      org.opencontainers.image.created="$BUILD_TIME_UTC"
WORKDIR /app
# The Alpine base runs .NET in invariant mode, where String.Normalize does nothing and accented titles never match their
# unaccented form in other sources. ICU is installed below; the culture stays invariant because LANG is unset.
ENV Urls=http://0.0.0.0:8080 \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false \
    HOME=/tmp \
    DOTNET_EnableDiagnostics=0 \
    COMPlus_EnableDiagnostics=0
COPY --from=build --chown=$APP_UID:$APP_UID /out/ ./
# Nightly schedules use IANA zones. Reuse timezone data from the pinned SDK
# image so the runtime supports Brussels/DST and configurable zone overrides.
COPY --from=build /usr/share/zoneinfo/ /usr/share/zoneinfo/
# The pinned Alpine base predates fixed OpenSSL and BusyBox packages. Keep explicit floors so the build fails rather than
# silently shipping vulnerable packages when the Alpine repository cannot supply the fixes. Remove each floor once the
# pinned Microsoft base image contains that fixed package version.
RUN apk add --no-cache --upgrade \
        'icu-libs' \
        'libcrypto3>=3.5.9-r1' 'libssl3>=3.5.9-r1' \
        'busybox>=1.37.0-r32' 'busybox-binsh>=1.37.0-r32' 'ssl_client>=1.37.0-r32' \
    && mkdir -p /app/App_Data && chown -R $APP_UID:$APP_UID /app/App_Data
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "PremiereCalendar.dll"]
