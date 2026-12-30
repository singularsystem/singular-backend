FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS base
WORKDIR /app
EXPOSE 8080

RUN set -eux; \
    apt-get update; \
    apt-get install -y --no-install-recommends ca-certificates curl fontconfig; \
    apt-get clean; rm -rf /var/lib/apt/lists/*

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["SingularSystem.csproj", "."]
RUN dotnet restore "./SingularSystem.csproj"
COPY . .
WORKDIR "/src/."
RUN dotnet build "./SingularSystem.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "./SingularSystem.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
COPY Resources/ ./Resources/
COPY Fonts/ ./Fonts/
RUN test -f Fonts/Poppins-Regular.ttf && \
    test -f Fonts/Poppins-Medium.ttf && \
    test -f Fonts/Poppins-SemiBold.ttf && \
    test -f Fonts/Poppins-Bold.ttf && \
    test -f Fonts/DMSans-Regular.ttf && \
    test -f Fonts/DMSans-Italic.ttf && \
    test -f Fonts/DMSans-Medium.ttf && \
    test -f Fonts/DMSans-SemiBold.ttf && \
    test -f Fonts/DMSans-Bold.ttf && \
    mkdir -p /app/dataprotection-keys && \
    chown -R app:app /app

ENV DATAPROTECTION_KEYS_DIR="/app/dataprotection-keys"
ENV ASPNETCORE_ENVIRONMENT=Production
ENV ASPNETCORE_URLS=http://+:8080

USER app

HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD curl -fsS -H "Host: api.singularsystem.com.br" http://localhost:8080/health || exit 1

ENTRYPOINT ["dotnet", "SingularSystem.dll"]
