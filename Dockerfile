# syntax=docker/dockerfile:1
# PublishIt image: the API host plus the Studio web app.

# Studio (React + Vite) -> static files.
FROM node:24-alpine AS studio
WORKDIR /studio
COPY studio/package.json studio/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY studio/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props PublishIt.slnx ./
COPY src/PublishIt.Core/PublishIt.Core.csproj src/PublishIt.Core/
COPY src/PublishIt.Database/PublishIt.Database.csproj src/PublishIt.Database/
COPY src/PublishIt.Rest/PublishIt.Rest.csproj src/PublishIt.Rest/
COPY src/PublishIt.Auth/PublishIt.Auth.csproj src/PublishIt.Auth/
COPY src/PublishIt.Storage/PublishIt.Storage.csproj src/PublishIt.Storage/
COPY src/PublishIt.Realtime/PublishIt.Realtime.csproj src/PublishIt.Realtime/
COPY src/PublishIt.Studio/PublishIt.Studio.csproj src/PublishIt.Studio/
COPY src/PublishIt.Host/PublishIt.Host.csproj src/PublishIt.Host/
# ^ When adding a new src/ project, add its .csproj above (restore runs before the full source copy, for layer caching).
RUN dotnet restore src/PublishIt.Host/PublishIt.Host.csproj
COPY src/ src/
RUN dotnet publish src/PublishIt.Host/PublishIt.Host.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app .
COPY --from=studio /studio/dist ./studio
ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080
# Storage volume mount point, owned by the non-root app user (a new named volume copies this ownership).
RUN mkdir -p /data/storage && chown $APP_UID /data/storage
USER $APP_UID
ENTRYPOINT ["dotnet", "PublishIt.Host.dll"]
