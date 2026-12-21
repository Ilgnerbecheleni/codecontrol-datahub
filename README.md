# CodeControl DataHub

Hub central de coleta e armazenamento de dados multivariáveis de devices industriais/IoT.
C# / .NET 10 (LTS), Clean Architecture.

## Estrutura

```
src/
  CodeControl.DataHub.Domain/        Regras de negócio puras (sem dependências externas)
  CodeControl.DataHub.Application/   Casos de uso, aquisição (supervisor/worker) e portas (interfaces)
  CodeControl.DataHub.Infrastructure/ Conectores (Modbus TCP), hosted services
tests/
  CodeControl.DataHub.Domain.Tests/
  CodeControl.DataHub.Application.Tests/
  CodeControl.DataHub.Infrastructure.Tests/   Unitários + integração com servidor Modbus em processo
```

Migrations e Api entram nas próximas etapas.
Regra de dependência: Api → Infrastructure → Application → Domain.

## Como rodar

```bash
dotnet build
dotnet test
```

Requer o SDK do .NET 10. Os testes usam xUnit v3 sobre o Microsoft.Testing.Platform (configurado em `global.json`).

## Etapas

- [x] (a) Domínio e cadastro de devices, variáveis e conexões
- [x] (b) Conector Modbus TCP (MQTT previsto)
- [x] (c) DataHub, barramento interno, cache e buffer
- [ ] (d) Persistência SQLite (padrão) e PostgreSQL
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

## Decisões de design

Ver [docs/decisions.md](docs/decisions.md).
