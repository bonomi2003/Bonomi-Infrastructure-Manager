FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Bonomi.BIM.sln ./
COPY src/ src/
COPY tests/ tests/
RUN dotnet restore src/Bonomi.BIM.Api/Bonomi.BIM.Api.csproj
RUN dotnet publish src/Bonomi.BIM.Api/Bonomi.BIM.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
EXPOSE 8080 8443
USER root
# libgssapi-krb5-2: o Npgsql sonda GSSAPI ao conectar; sem ela o log mostra um erro inofensivo.
RUN apt-get update && apt-get install -y --no-install-recommends libgssapi-krb5-2 && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /var/lib/bim/ca /var/lib/bim/keys && chown $APP_UID /var/lib/bim/ca /var/lib/bim/keys
USER $APP_UID
ENTRYPOINT ["dotnet", "Bonomi.BIM.Api.dll"]
