FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
WORKDIR /source
COPY global.json Instaffo.Monitor.sln ./
COPY src/Instaffo.Monitor/Instaffo.Monitor.csproj src/Instaffo.Monitor/packages.lock.json src/Instaffo.Monitor/
COPY tests/Instaffo.Monitor.Tests/Instaffo.Monitor.Tests.csproj tests/Instaffo.Monitor.Tests/packages.lock.json tests/Instaffo.Monitor.Tests/
RUN dotnet restore --locked-mode
COPY src/ src/
COPY tests/ tests/
RUN dotnet test --configuration Release --no-restore
RUN dotnet publish src/Instaffo.Monitor --configuration Release --no-restore --output /publish /p:UseAppHost=false

# The browser version exactly matches the Microsoft.Playwright NuGet version.
# Includes Chromium and its Linux libraries; no browser download at container startup.
FROM mcr.microsoft.com/playwright/dotnet:v1.64.1-noble AS runtime
WORKDIR /app
ENV DOTNET_ENVIRONMENT=Production \
    Monitor__DatabasePath=/data/jobs.db \
    Monitor__PollSeconds=20 \
    Monitor__AutoClaimEnabled=false \
    Monitor__AutoReplaceEnabled=false
RUN mkdir -p /data /state && chown -R pwuser:pwuser /data /state /app
COPY --from=build --chown=pwuser:pwuser /publish/ ./
USER pwuser
EXPOSE 8080
ENTRYPOINT ["dotnet", "Instaffo.Monitor.dll"]

FROM runtime AS browser-tests
USER root
COPY --from=build --chown=pwuser:pwuser /source/tests/Instaffo.Monitor.Tests/bin/Release/net10.0/ /tests/
USER pwuser
ENV RUN_BROWSER_TESTS=true CLAIMS_SCREENSHOT_PATH=/tmp/claims-acceptance.png
RUN dotnet vstest /tests/Instaffo.Monitor.Tests.dll

FROM runtime AS final
