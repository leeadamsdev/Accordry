FROM mcr.microsoft.com/dotnet/sdk:11.0.101@sha256:2a660309f71c98a08ed4f643fa97af262918c1ceb692121c05b08ad9b5e36e01 AS restore
WORKDIR /src
COPY global.json NuGet.Config Directory.Build.props Directory.Packages.props ./
WORKDIR /src/backend/src/Accordry.Api
COPY backend/src/Accordry.Api/Accordry.Api.csproj backend/src/Accordry.Api/packages.lock.json ./
RUN dotnet restore --locked-mode

FROM restore AS publish
COPY backend/src/Accordry.Api/ ./
RUN dotnet publish --configuration Release --no-restore --output /out -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0.1-resolute-chiseled-extra@sha256:62902a8f21a98ade71a906ba685357939da9c385528ca7b36a3708f04e676e7f
WORKDIR /app
COPY --from=publish /out/ ./
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Accordry.Api.dll"]
