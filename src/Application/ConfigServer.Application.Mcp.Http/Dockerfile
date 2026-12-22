# The config server MCP server (streamable HTTP). Build context: src/
#   docker build -f src/Application/ConfigServer.Application.Mcp.Http/Dockerfile src
# Listens on 8080 as the non-root "app" user. Needs CONFIG_SERVER_URL, CONFIG_SERVER_API_KEY (its own API key for the
# config server) and CONFIG_SERVER_MCP_HTTP_TOKEN (what MCP clients send as a bearer token). See docs/mcp.md.
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
EXPOSE 8080

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY ["Application/ConfigServer.Application.Mcp.Http/ConfigServer.Application.Mcp.Http.csproj", "Application/ConfigServer.Application.Mcp.Http/"]
COPY ["Application/ConfigServer.Mcp.Core/ConfigServer.Mcp.Core.csproj", "Application/ConfigServer.Mcp.Core/"]
RUN dotnet restore "Application/ConfigServer.Application.Mcp.Http/ConfigServer.Application.Mcp.Http.csproj"
COPY . .
WORKDIR "/src/Application/ConfigServer.Application.Mcp.Http"
ARG VERSION=0.0.0-dev
RUN dotnet publish "ConfigServer.Application.Mcp.Http.csproj" -c Release -p:Version=${VERSION} -o /app/publish

FROM base AS final
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_URLS=http://+:8080 \
    HOME=/tmp
USER app
ENTRYPOINT ["dotnet", "ConfigServer.Application.Mcp.Http.dll"]
