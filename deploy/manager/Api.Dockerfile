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
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Bonomi.BIM.Api.dll"]
