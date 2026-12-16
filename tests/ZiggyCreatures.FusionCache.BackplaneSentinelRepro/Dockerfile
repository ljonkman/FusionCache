# Build context: the repository root (see docker-compose.yml), so the app builds against the FusionCache sources
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG STACKEXCHANGE_REDIS_VERSION=3.4.35
WORKDIR /repo
COPY Directory.Build.props global.json ./
COPY src/ZiggyCreatures.FusionCache/ src/ZiggyCreatures.FusionCache/
COPY src/ZiggyCreatures.FusionCache.Backplane.StackExchangeRedis/ src/ZiggyCreatures.FusionCache.Backplane.StackExchangeRedis/
COPY tests/ZiggyCreatures.FusionCache.BackplaneSentinelRepro/*.csproj tests/ZiggyCreatures.FusionCache.BackplaneSentinelRepro/
COPY tests/ZiggyCreatures.FusionCache.BackplaneSentinelRepro/Program.cs tests/ZiggyCreatures.FusionCache.BackplaneSentinelRepro/
RUN dotnet publish tests/ZiggyCreatures.FusionCache.BackplaneSentinelRepro -c Release -f net10.0 -o /out -p:StackExchangeRedisVersion=$STACKEXCHANGE_REDIS_VERSION

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /out .
ENTRYPOINT ["dotnet", "ZiggyCreatures.FusionCache.BackplaneSentinelRepro.dll"]
