# One target per application: docker build --target api .

# Base images are pinned by digest, so the same commit always starts from the same files.
# Dependabot proposes the new digests, including the monthly .NET security updates.
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS source
WORKDIR /source
COPY . .

# Chiseled image: no shell and no package manager, runs as a non-root user.
# The "extra" variant keeps ICU and time zone data, so cultures work as they do in the IDE.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra@sha256:d423e62cc92855b5bfcd0ddde7d03d11731d5e689ec82f7e93a1756302a400a8 AS runtime
WORKDIR /app
EXPOSE 8080

# "docker compose build" builds all images at once. NuGet cannot share its package folder between containers,
# so only one of them may use the cache at a time.
FROM source AS api-publish
RUN --mount=type=cache,target=/root/.nuget/packages,sharing=locked \
    dotnet publish src/CashBridge.Api -c Release -o /app

FROM runtime AS api
COPY --from=api-publish /app .
ENTRYPOINT ["dotnet", "CashBridge.Api.dll"]

FROM source AS backoffice-publish
RUN --mount=type=cache,target=/root/.nuget/packages,sharing=locked \
    dotnet publish src/CashBridge.BackOffice -c Release -o /app

FROM runtime AS backoffice
COPY --from=backoffice-publish /app .
ENTRYPOINT ["dotnet", "CashBridge.BackOffice.dll"]

FROM source AS provider-simulator-publish
RUN --mount=type=cache,target=/root/.nuget/packages,sharing=locked \
    dotnet publish simulators/CashBridge.Simulators.Provider -c Release -o /app

FROM runtime AS provider-simulator
COPY --from=provider-simulator-publish /app .
ENTRYPOINT ["dotnet", "CashBridge.Simulators.Provider.dll"]

FROM source AS device-simulator-publish
RUN --mount=type=cache,target=/root/.nuget/packages,sharing=locked \
    dotnet publish simulators/CashBridge.Simulators.Device -c Release -o /app
RUN mkdir /data

FROM runtime AS device-simulator
COPY --from=device-simulator-publish /app .
# A new volume takes its owner from this directory. Without it the non-root user could not write there.
COPY --from=device-simulator-publish --chown=$APP_UID:$APP_UID /data /data
ENTRYPOINT ["dotnet", "CashBridge.Simulators.Device.dll"]
