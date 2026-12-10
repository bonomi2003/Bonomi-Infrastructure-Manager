FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Bonomi.BIM.sln ./
COPY src/ src/
COPY tests/ tests/
RUN dotnet restore src/Bonomi.BIM.Api/Bonomi.BIM.Api.csproj
RUN dotnet publish src/Bonomi.BIM.Api/Bonomi.BIM.Api.csproj -c Release -o /app --no-restore

# Pacotes do agente servidos pelo próprio BIM em /agent/ (SDD §29, D48): Windows Server, Linux x64 e Linux ARM64.
FROM build AS agent
ARG BIM_VERSION=dev
RUN apt-get update && apt-get install -y --no-install-recommends zip && rm -rf /var/lib/apt/lists/*
RUN set -e; mkdir -p /agent-packages; \
    for rid in win-x64 linux-x64 linux-arm64; do \
      dotnet publish src/Bonomi.BIM.Agent/Bonomi.BIM.Agent.csproj -c Release -r $rid --self-contained \
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o /out/$rid; \
      if [ $rid = win-x64 ]; then (cd /out/$rid && zip -qr /agent-packages/bonomi-agent-$rid.zip .); \
      else tar -C /out/$rid -czf /agent-packages/bonomi-agent-$rid.tar.gz .; fi; \
    done; \
    echo "$BIM_VERSION" > /agent-packages/VERSION
COPY deploy/agent/install.sh deploy/agent/install.ps1 /agent-packages/

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
COPY --from=agent /agent-packages ./agent-packages
EXPOSE 8080 8443
USER root
# libgssapi-krb5-2: o Npgsql sonda GSSAPI ao conectar; sem ela o log mostra um erro inofensivo.
RUN apt-get update && apt-get install -y --no-install-recommends libgssapi-krb5-2 && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /var/lib/bim/ca /var/lib/bim/keys && chown $APP_UID /var/lib/bim/ca /var/lib/bim/keys
USER $APP_UID
ENTRYPOINT ["dotnet", "Bonomi.BIM.Api.dll"]
