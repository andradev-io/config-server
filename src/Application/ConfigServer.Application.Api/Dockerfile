# The config server API. Build context: src/
#   docker build -f src/Application/ConfigServer.Application.Api/Dockerfile src
# Listens on 8080 as the non-root "app" user (uid 1654). Volumes: /app/config-files (the configurations) and /app/data
# (users, API keys, token signing key). See deploy/docker-compose.yaml.
#See https://aka.ms/containerfastmode to understand how Visual Studio uses this Dockerfile to build your images for faster debugging.

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
EXPOSE 8080

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY ["Application/ConfigServer.Application.Api/ConfigServer.Application.Api.csproj", "Application/ConfigServer.Application.Api/"]
RUN dotnet restore "Application/ConfigServer.Application.Api/ConfigServer.Application.Api.csproj"
COPY . .
WORKDIR "/src/Application/ConfigServer.Application.Api"
RUN dotnet build "ConfigServer.Application.Api.csproj" -c Release -o /app/build

FROM build AS publish
RUN dotnet publish "ConfigServer.Application.Api.csproj" -c Release -o /app/publish

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
# An example application, so a new install has something to open. A new named volume starts with a copy of it; mounting
# your own folder hides it.
RUN mkdir -p data config-files/example \
    && printf '{"environments":[{"name":"dev","order":1}]}\n' > config-files/_environments.json \
    && printf '{\n  "message": "hello from config server",\n  "debug": false\n}\n' > config-files/example/default.json \
    && printf '{\n  "debug": true\n}\n' > config-files/example/dev.json \
    && chown -R app:app data config-files
ENV ASPNETCORE_ENVIRONMENT=Production \
    HOME=/tmp
USER app
ENTRYPOINT ["dotnet", "ConfigServer.Application.Api.dll"]
