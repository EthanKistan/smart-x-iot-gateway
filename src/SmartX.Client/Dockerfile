# Build context is the repository root: docker build -f src/SmartX.Client/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY src/SmartX.Core/SmartX.Core.csproj     src/SmartX.Core/
COPY src/SmartX.Client/SmartX.Client.csproj src/SmartX.Client/
RUN dotnet restore src/SmartX.Client/SmartX.Client.csproj

COPY src/SmartX.Core/   src/SmartX.Core/
COPY src/SmartX.Client/ src/SmartX.Client/
RUN dotnet publish src/SmartX.Client/SmartX.Client.csproj -c Release -o /app/publish --no-restore

# The published client is static files, so it does not need a .NET runtime at all.
FROM nginx:alpine AS runtime
COPY --from=build /app/publish/wwwroot /usr/share/nginx/html
COPY src/SmartX.Client/nginx.conf /etc/nginx/conf.d/default.conf
EXPOSE 8080
