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
- Named Pipes (`System.IO.Pipes` + `System.IO.Pipes.AccessControl`, do próprio .NET) e
  `Microsoft.Extensions.Hosting.WindowsServices` no serviço (etapa 2).
- Futuro: MQTTnet (etapa 4), Modbus (FluentModbus ou NModbus, etapa 3), biblioteca de gráficos (etapa 6) — sempre validando licença comercial e manutenção antes.

## Arquitetura (resumo)

Clean Architecture com dependências apontando para o `Core`. A interface **nunca** acessa
equipamentos: usa `IRuntimeClient` (Contracts). Desde a etapa 2, o `AcquisitionEngine` roda no
serviço do Windows e a interface usa `PipeRuntimeClient` (Named Pipes, cache por polling,
reconexão). Sem serviço, a interface sobe o motor integrado (modo `auto`). Detalhes: [docs/Architecture.md](docs/Architecture.md).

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
| 2026-12-21 | IPC por Named Pipes com JSON + prefixo de tamanho, versão no envelope | Sem dependência extra (gRPC traria Kestrel/HTTP2); legível em log; versão evita incompatibilidade silenciosa |
| 2026-12-21 | Polling de 500 ms em vez de push | Mais simples e robusto para reconexão; volume atual é pequeno; reavaliar na etapa 6 |
| 2026-12-21 | Motor integrado mantido como fallback (`--runtime auto`) | Desenvolvimento sem instalar serviço; máquina sem serviço continua utilizável |
| 2026-12-21 | Interface e serviço compartilham o `config.db`; interface só pede `Reload` | Menor mudança para a etapa 2; script dá permissão de modificação a Usuários na pasta de dados |
| 2026-12-21 | Estado desejado da aquisição persistido no serviço | Após reboot ou reinício por falha, a coleta volta ao último estado escolhido |

## Progresso

- [x] **Etapa 1** — fundação, login, interface, cadastro de dispositivos/variáveis, simulador,
  motor de aquisição, monitoramento, painel, diagnósticos, configurações, testes, CI.
- [x] **Etapa 2** — serviço do Windows + Named Pipes (coleta sem a interface aberta).
- [ ] Etapas 3 a 10 — ver [ROADMAP.md](ROADMAP.md).

### Evidências da etapa 1

- `dotnet build` da solução: 0 avisos, 0 erros (avisos tratados como erro).
- `dotnet test`: 66 testes passando (unidade + integração com SQLite real, fluxo ponta a ponta com
  reinício do aplicativo).
- Teste de fumaça da interface no Windows (CI): abre todas as telas, tema claro, editores; falha em
  erro de binding; capturas no branch `ci-screenshots`.

### Evidências da etapa 2

- Build: 0 avisos, 0 erros. `dotnet test`: 75 testes (9 novos de pipe: controle e valores ao vivo,
  teste de conexão, estado persistido, queda e volta do servidor, logs do serviço, logs sem duplicidade, sondagem,
  versão incompatível, mensagem gigante, restauração do estado). Integração rodada 5× sem falhas.
- CI no Windows: publica e instala o serviço real com o script, roda a interface com
  `--require-service` e confere que o serviço continua rodando depois que a interface fecha.

### Limitações conhecidas

- Qualquer usuário autenticado da máquina pode comandar o serviço pelo pipe (o nome do usuário vai
  só para auditoria). Autorização por perfil: etapa 8.
- A interface grava o cadastro direto no `config.db` compartilhado; o serviço apenas recarrega.
- Atualização por polling (500 ms); sem push de eventos.
- Só existe o usuário administrador criado na primeira execução (cadastro de usuários: etapa 8).
- Sem histórico, alarmes, MQTT, Modbus, exportações ou licenciamento — telas aparecem como
  "EM BREVE" com a etapa prevista, sem simular funcionamento.
- O layout da interface ainda não foi validado em monitores de alta densidade (DPI > 150 %).

## Próximos passos (etapa 3: Modbus)

1. Avaliar FluentModbus x NModbus (licença comercial, manutenção, suporte a RTU) antes de adicionar.
2. Driver Modbus TCP e RTU como `IProtocolDriver` em `CodeControl.Protocols.Modbus`, com um
   `IProtocolDriverProvider` registrado (serviço e motor integrado).
3. Agrupamento de leituras contíguas, ordem de bytes/palavras, timeouts e reconexão por dispositivo.
4. Editor de dispositivo/variável com os campos Modbus e testes com servidor Modbus em memória.

## Como retomar

```powershell
dotnet build; dotnet test --solution CodeControl.DataHub.sln
dotnet run --project src/CodeControl.Desktop -- --data-dir .\dados-dev
# com o motor em processo separado:
dotnet run --project src/CodeControl.Service -- --data-dir .\dados-dev
dotnet run --project src/CodeControl.Desktop -- --data-dir .\dados-dev --runtime service
```

Convenções e passo a passo para novas telas/protocolos: [docs/Development.md](docs/Development.md).
