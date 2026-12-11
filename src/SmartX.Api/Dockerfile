# Build context is the repository root: docker build -f src/SmartX.Api/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore against the project files alone first, so a source-only edit reuses the
# cached restore layer instead of re-downloading every package.
COPY src/SmartX.Core/SmartX.Core.csproj src/SmartX.Core/
COPY src/SmartX.Api/SmartX.Api.csproj  src/SmartX.Api/
RUN dotnet restore src/SmartX.Api/SmartX.Api.csproj

COPY src/SmartX.Core/ src/SmartX.Core/
COPY src/SmartX.Api/  src/SmartX.Api/
RUN dotnet publish src/SmartX.Api/SmartX.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

# The database, the attachment key and the encrypted attachments all live under App_Data;
# docker-compose mounts one volume over the whole folder so they survive a rebuild together.
RUN mkdir -p /app/App_Data/attachments

ENTRYPOINT ["dotnet", "SmartX.Api.dll"]
