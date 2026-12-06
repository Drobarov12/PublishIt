# syntax=docker/dockerfile:1
# PublishIt API image. A Studio build stage is added in M7.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props PublishIt.slnx ./
COPY src/PublishIt.Core/PublishIt.Core.csproj src/PublishIt.Core/
COPY src/PublishIt.Database/PublishIt.Database.csproj src/PublishIt.Database/
COPY src/PublishIt.Host/PublishIt.Host.csproj src/PublishIt.Host/
RUN dotnet restore src/PublishIt.Host/PublishIt.Host.csproj
COPY src/ src/
RUN dotnet publish src/PublishIt.Host/PublishIt.Host.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "PublishIt.Host.dll"]
