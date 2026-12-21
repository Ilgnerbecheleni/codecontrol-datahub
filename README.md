# CodeControl DataHub

Hub central de coleta e armazenamento de dados multivariáveis de devices industriais/IoT.
C# / .NET 10 (LTS), Clean Architecture.

## Estrutura

```
src/
  CodeControl.DataHub.Domain/        Regras de negócio puras (sem dependências externas)
  CodeControl.DataHub.Application/   Casos de uso, aquisição (supervisor/worker) e portas (interfaces)
  CodeControl.DataHub.Infrastructure/ Conectores (Modbus TCP), barramento, EF Core, hosted services
  CodeControl.DataHub.Migrations.Sqlite/    Migrations do SQLite
  CodeControl.DataHub.Migrations.Postgres/  Migrations do PostgreSQL
tests/
  CodeControl.DataHub.Domain.Tests/
  CodeControl.DataHub.Application.Tests/
  CodeControl.DataHub.Infrastructure.Tests/   Unitários + integração (Modbus em processo, SQLite, PostgreSQL via Testcontainers)
```

A Api entra na etapa (e).
Regra de dependência: Api → Infrastructure → Application → Domain.

## Como rodar

```bash
dotnet build
dotnet test
```

Requer o SDK do .NET 10. Os testes de PostgreSQL usam Docker (Testcontainers) e são pulados se ele não estiver disponível. Os testes usam xUnit v3 sobre o Microsoft.Testing.Platform (configurado em `global.json`).

## Etapas

- [x] (a) Domínio e cadastro de devices, variáveis e conexões
- [x] (b) Conector Modbus TCP (MQTT previsto)
- [x] (c) DataHub, barramento interno, cache e buffer
- [x] (d) Persistência SQLite (padrão) e PostgreSQL
- [ ] (e) API REST + OpenAPI

## Configuração da aquisição

```json
"DataHub": {
  "Acquisition": {
    "ReconnectBaseDelay": "00:00:01",
    "ReconnectMaxDelay": "00:01:00",
    "MaxReconnectAttempts": 10,
    "FaultedCooldown": "00:05:00",
    "ReconcileInterval": "00:00:30",
    "JitterRatio": 0.2
  }
}
```

## Banco de dados

SQLite é o padrão e não precisa de configuração. Para PostgreSQL:

```bash
export DataHub__Persistence__Provider=Postgres
export DataHub__Persistence__ConnectionString="Host=...;Database=datahub;Username=...;Password=..."
```

Retenção e lote:

```json
"DataHub": {
  "Persistence": {
    "Batch": { "MaxSize": 500, "FlushInterval": "00:00:02", "MaxPending": 50000 },
    "Retention": { "Enabled": true, "Days": 30, "RunEvery": "01:00:00" }
  }
}
```

Nova migration (exemplo para os dois providers):

```bash
dotnet tool install --global dotnet-ef
dotnet ef migrations add NomeDaMudanca --project src/CodeControl.DataHub.Migrations.Sqlite --startup-project src/CodeControl.DataHub.Migrations.Sqlite --output-dir Migrations
dotnet ef migrations add NomeDaMudanca --project src/CodeControl.DataHub.Migrations.Postgres --startup-project src/CodeControl.DataHub.Migrations.Postgres --output-dir Migrations
```

## Decisões de design

Ver [docs/decisions.md](docs/decisions.md).
