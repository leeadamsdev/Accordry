FROM mcr.microsoft.com/dotnet/sdk:11.0.101@sha256:2a660309f71c98a08ed4f643fa97af262918c1ceb692121c05b08ad9b5e36e01 AS restore
WORKDIR /src
RUN mkdir /protection && mkdir -m 0700 /mail-keys
COPY global.json NuGet.Config Directory.Build.props Directory.Packages.props ./
COPY backend/src/Accordry.Persistence/Accordry.Persistence.csproj backend/src/Accordry.Persistence/packages.lock.json backend/src/Accordry.Persistence/

FROM restore AS api-build
WORKDIR /src/backend/src/Accordry.Api
COPY backend/src/Accordry.Api/Accordry.Api.csproj backend/src/Accordry.Api/packages.lock.json ./
RUN dotnet restore --locked-mode
COPY backend/src/Accordry.Persistence/ ../Accordry.Persistence/
COPY backend/src/Accordry.Api/ ./
RUN dotnet publish --configuration Release --no-restore --output /out -p:UseAppHost=false

FROM restore AS migrator-build
WORKDIR /src/backend/src/Accordry.Migrator
COPY backend/src/Accordry.Migrator/Accordry.Migrator.csproj backend/src/Accordry.Migrator/packages.lock.json ./
RUN dotnet restore --locked-mode
COPY backend/src/Accordry.Persistence/ ../Accordry.Persistence/
COPY backend/src/Accordry.Migrator/ ./
RUN dotnet publish --configuration Release --no-restore --output /out -p:UseAppHost=false

FROM restore AS worker-build
WORKDIR /src/backend/src/Accordry.Worker
COPY backend/src/Accordry.Worker/Accordry.Worker.csproj backend/src/Accordry.Worker/packages.lock.json ./
RUN dotnet restore --locked-mode
COPY backend/src/Accordry.Persistence/ ../Accordry.Persistence/
COPY backend/src/Accordry.Worker/ ./
RUN dotnet publish --configuration Release --no-restore --output /out -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0.1-resolute-chiseled-extra@sha256:62902a8f21a98ade71a906ba685357939da9c385528ca7b36a3708f04e676e7f AS runtime
WORKDIR /app
COPY --from=restore --chown=$APP_UID:$APP_UID /protection/ ./protection/
COPY --from=restore --chown=$APP_UID:$APP_UID /mail-keys/ ./mail-keys/
USER $APP_UID

FROM runtime AS migrator
COPY --from=migrator-build /out/ ./
ENTRYPOINT ["dotnet", "Accordry.Migrator.dll"]

FROM runtime AS worker
COPY --from=worker-build /out/ ./
ENTRYPOINT ["dotnet", "Accordry.Worker.dll"]

FROM runtime AS api
COPY --from=api-build /out/ ./
EXPOSE 8080
ENTRYPOINT ["dotnet", "Accordry.Api.dll"]
