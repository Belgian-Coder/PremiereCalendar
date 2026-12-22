# Prepared Linux/amd64 browser image for the Browser test suite (glibc profile).
#
# The official Playwright image supplies Chromium, Firefox, WebKit and their system libraries for the Playwright
# version this project pins (Microsoft.Playwright.Xunit.v3 in tests/PremiereCalendar.BrowserTests); the .NET SDK
# that global.json pins is copied in from the official SDK image of the same Ubuntu release. Keep the Playwright tag
# equal to the pinned package version: a package bump needs a new image with matching browser builds.
# Build and run commands: docs/Testing.md ("Prepared browser image").
FROM mcr.microsoft.com/dotnet/sdk:11.0.101-resolute@sha256:2a660309f71c98a08ed4f643fa97af262918c1ceb692121c05b08ad9b5e36e01 AS sdk

FROM mcr.microsoft.com/playwright/dotnet:v1.66.1-resolute@sha256:cc8193ae7319c3d0b684e759227707f5468e48588492b1fc0f53c57b5042ebec
COPY --from=sdk /usr/share/dotnet/ /usr/share/dotnet/
ENV DOTNET_ROOT=/usr/share/dotnet \
    PATH=/usr/share/dotnet:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin \
    DOTNET_GENERATE_ASPNET_CERTIFICATE=false \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=true \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
