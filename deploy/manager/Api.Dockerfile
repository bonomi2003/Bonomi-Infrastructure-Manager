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
RUN mkdir -p /var/lib/bim/ca && chown $APP_UID /var/lib/bim/ca
USER $APP_UID
ENTRYPOINT ["dotnet", "Bonomi.BIM.Api.dll"]
