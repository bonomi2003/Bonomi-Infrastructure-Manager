# "Servidor Linux limpo" do teste do instalador (SDD §29.3): Debian com as bibliotecas que o .NET precisa
# (libicu, libssl) e o curl. Nada do BIM vem pré-instalado: o agente chega pelo install.sh servido pelo BIM.
FROM mcr.microsoft.com/dotnet/runtime-deps:10.0
USER root
RUN apt-get update && apt-get install -y --no-install-recommends curl ca-certificates && rm -rf /var/lib/apt/lists/*
CMD ["sleep", "infinity"]
