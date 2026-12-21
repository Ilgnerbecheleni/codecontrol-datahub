# PROJECT_CONTEXT — CodeControl DataHub

Documento de contexto para quem (pessoa ou IA) continuar o desenvolvimento. Atualize ao fim de cada etapa.

## Objetivo

Concentrador de dados industriais (gateway IoT) **nativo para Windows**: coleta variáveis de
equipamentos (Modbus TCP/RTU, MQTT e, nesta fase, simulador), monitora em tempo real, armazena
histórico, publica dados, gera alarmes e relatórios. Funciona **offline**, sem navegador, sem
servidor externo, sem Docker/Python/Electron/WebView e sem componentes pagos.

Público: integradores e equipes de manutenção/automação. Interface 100% em português do Brasil.

## Stack

- C# / .NET 10 (LTS), WPF com MVVM (CommunityToolkit.Mvvm 8.4), Generic Host + DI.
- SQLite (Microsoft.Data.Sqlite) + Dapper para configuração; Serilog para logs.
- `System.Threading.Channels` no motor de aquisição.
- Testes: xunit.v3 + Shouldly no Microsoft.Testing.Platform.
- Futuro: MQTTnet (etapa 4), Modbus (FluentModbus ou NModbus, etapa 3), Named Pipes (etapa 2),
  biblioteca de gráficos (etapa 6) — sempre validando licença comercial e manutenção antes.

## Arquitetura (resumo)

Clean Architecture com dependências apontando para o `Core`. A interface **nunca** acessa
equipamentos: usa `IRuntimeClient` (Contracts). Na etapa 1, o `AcquisitionEngine` roda no processo
da interface; na etapa 2 será hospedado no serviço do Windows e acessado por Named Pipes, sem mudar
os ViewModels. Detalhes: [docs/Architecture.md](docs/Architecture.md).

## Decisões registradas

| Data | Decisão | Motivo |
|---|---|---|
| 2026-12-21 | Recomeçar do zero; código antigo (EF Core, FluentModbus, sem UI) removido | Pedido do responsável pelo produto; nova especificação com interface WPF |
| 2026-12-21 | Dapper em vez de EF Core | Cadastro simples, SQL explícito, menos dependências e inicialização rápida |
| 2026-12-21 | PBKDF2-SHA256 600k (biblioteca do .NET) em vez de Argon2id | Sem dependência externa; recomendação OWASP atual; formato permite subir iterações |
| 2026-12-21 | Sem biblioteca de UI de terceiros; estilos próprios | Controle visual total, sem licença/dependência extra |
| 2026-12-21 | Gráfico de tendência próprio (`TrendChart`); ScottPlot adiado | ScottPlot.WPF traz OpenTK + SkiaSharp; desnecessário para o painel |
| 2026-12-21 | Motor no processo da interface na etapa 1 | Entrega funcional mais cedo; contrato `IRuntimeClient` já isola a troca na etapa 2 |
| 2026-12-21 | Validação da interface via GitHub Actions (`windows-latest`) com `--smoke-test` | Ambiente de desenvolvimento automatizado é Linux; WPF só executa no Windows |
| 2026-12-21 | Layout da interface em `%LOCALAPPDATA%`, dados em `%ProgramData%` | Layout é preferência do usuário; dados são da máquina (compartilhados com o serviço) |

## Progresso

- [x] **Etapa 1** — fundação, login, interface, cadastro de dispositivos/variáveis, simulador,
  motor de aquisição, monitoramento, painel, diagnósticos, configurações, testes, CI.
- [ ] Etapa 2 — serviço do Windows + Named Pipes.
- [ ] Etapas 3 a 10 — ver [ROADMAP.md](ROADMAP.md).

### Evidências da etapa 1

- `dotnet build` da solução: 0 avisos, 0 erros (avisos tratados como erro).
- `dotnet test`: 66 testes passando (unidade + integração com SQLite real, fluxo ponta a ponta com
  reinício do aplicativo).
- Teste de fumaça da interface no Windows (CI): abre todas as telas, tema claro, editores; falha em
  erro de binding; capturas no branch `ci-screenshots`.

### Limitações conhecidas (etapa 1)

- Fechar o aplicativo para a aquisição (motor no processo da interface).
- `CodeControl.Service` só hospeda o motor; não há canal interface ↔ serviço.
- Só existe o usuário administrador criado na primeira execução (cadastro de usuários: etapa 8).
- Sem histórico, alarmes, MQTT, Modbus, exportações ou licenciamento — telas aparecem como
  "EM BREVE" com a etapa prevista, sem simular funcionamento.
- O layout da interface ainda não foi validado em monitores de alta densidade (DPI > 150 %).

## Próximos passos (etapa 2)

1. Hospedar o `AcquisitionEngine` no `CodeControl.DataHub.Service` com `AutoStart`.
2. Definir o protocolo de mensagens (JSON com versão) sobre Named Pipes, com ACL do pipe restrita.
3. Implementar `PipeRuntimeClient : IRuntimeClient` na interface, com reconexão e indicação de
   "serviço indisponível" na barra de status.
4. Notificar o serviço quando o cadastro mudar (hoje `IConfigurationChangeNotifier` é local).
5. Scripts de instalação/remoção do serviço (`sc.exe`) e documentação.

## Como retomar

```powershell
dotnet build; dotnet test --solution CodeControl.DataHub.sln
dotnet run --project src/CodeControl.Desktop -- --data-dir .\dados-dev
```

Convenções e passo a passo para novas telas/protocolos: [docs/Development.md](docs/Development.md).
