# Bonomi Infrastructure Manager (BIM)

Plataforma da Bonomi Sistemas para gerenciar, monitorar, sincronizar e recuperar ambientes distribuídos
(servidores, Docker, SQL Server), começando pela infraestrutura do Fiado Digital.

- Especificação funcional: v1.0
- Design: [docs/SDD.md](docs/SDD.md)
- Abordagem: monólito modular + agentes, **TDD** (teste primeiro, sempre)

## Estrutura

```
src/
  Bonomi.BIM.Domain          regras de negócio puras (servidores, cadeia de LSN, sincronização, failover, alertas, auditoria)
  Bonomi.BIM.Application     casos de uso e portas
  Bonomi.BIM.Infrastructure  EF Core + PostgreSQL, repositórios, auditoria encadeada
  Bonomi.BIM.Contracts       DTOs de API e de agente
  Bonomi.BIM.Api             REST /api/v1, OpenAPI, health checks
  Bonomi.BIM.Agent           Bonomi Infrastructure Agent (.NET Worker / systemd / Windows Service)
  Bonomi.BIM.Web             React + TypeScript + Material UI
tests/
  Bonomi.BIM.UnitTests       domínio + aplicação (xUnit)
  Bonomi.BIM.Api.Tests       API via WebApplicationFactory
  Bonomi.BIM.Agent.Tests     agente (fila SQLite, métricas, dispatcher, heartbeat offline)
deploy/                      Docker Compose do BIM-01, Dockerfiles da API, Web e agente
docs/                        SDD e imagens de referência
```

## Pré-requisitos

- .NET SDK 10.0.1xx
- Node.js 22+
- Docker (para o compose)

## Testes

```bash
dotnet test                       # backend + agente
cd src/Bonomi.BIM.Web && npm ci && npm test
```

## Executar em desenvolvimento

```bash
# API em http://localhost:8080 (banco em memória, chave admin "dev-admin-key")
dotnet run --project src/Bonomi.BIM.Api

# Frontend em http://localhost:5173 (proxy para a API)
cd src/Bonomi.BIM.Web
npm install
npm run dev   # no modo dev o frontend ja usa a chave dev-admin-key
```

Cadastrar um servidor e registrar um agente:

```bash
curl -X POST http://localhost:8080/api/v1/servers \
  -H "X-Api-Key: dev-admin-key" -H "Content-Type: application/json" \
  -d '{"name":"APP-01","privateIp":"10.8.0.11","environmentId":"00000000-0000-0000-0000-0000000000aa"}'
# resposta traz server.id e enrollmentToken (exibido uma única vez, válido por 24 h)

Agent__ServerUrl=http://localhost:8080/ Agent__ServerId=<server.id> \
Agent__EnrollmentToken=<token> Agent__StateDirectory=./.agent-state \
dotnet run --project src/Bonomi.BIM.Agent
```

## Executar com Docker Compose (BIM-01)

```bash
cp deploy/.env.example deploy/.env   # troque as senhas
docker compose -f deploy/docker-compose.yml up -d --build
# API: http://localhost:8080   Web: http://localhost:8081   OpenAPI: http://localhost:8080/openapi/v1.json
```

## Migrações (PostgreSQL)

```bash
dotnet tool restore
ConnectionStrings__Bim="Host=localhost;Database=bim;Username=bim;Password=..." \
dotnet ef migrations add <Nome> -p src/Bonomi.BIM.Infrastructure -s src/Bonomi.BIM.Api -o Persistence/Migrations
```

## Segurança (incremento 1)

As rotas administrativas exigem `X-Api-Key` (variável `Security__AdminApiKey`); sem chave configurada, a API recusa tudo.
Agentes usam identidade própria (`Authorization: Bearer <credencial>`) obtida com token de instalação de uso único.
Identity/OIDC com MFA e gRPC mTLS para agentes chegam no sprint 2 (ver SDD §7 e §9).
