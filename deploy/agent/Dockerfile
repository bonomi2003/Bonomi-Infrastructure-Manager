FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
# O agente referencia Contracts, Domain e Agent.SqlServer: copiar src/ inteiro evita esquecer um projeto.
COPY src/ src/
RUN dotnet publish src/Bonomi.BIM.Agent/Bonomi.BIM.Agent.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /app .
ENV Agent__StateDirectory=/var/lib/bonomi-agent
VOLUME /var/lib/bonomi-agent
ENTRYPOINT ["dotnet", "Bonomi.BIM.Agent.dll"]
