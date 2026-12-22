# PROJECT_CONTEXT — CodeControl DataHub

Documento de contexto para quem (pessoa ou IA) continuar o desenvolvimento. Atualize ao fim de cada etapa.

## Objetivo

Concentrador de dados industriais (gateway IoT) **nativo para Windows**: coleta variáveis de
equipamentos (Modbus TCP/RTU e simulador; MQTT na etapa 4), monitora em tempo real, armazena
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
- Modbus: implementação própria + System.IO.Ports (MIT); FluentModbus (MIT) só em testes e `tools/`.
- Gráficos: ScottPlot 5.1 (MIT) na tela Históricos; XLSX: DocumentFormat.OpenXml 3.5 (MIT); PDF: escritor próprio
  (PDFsharp 6.5 é AGPL, QuestPDF é pago para empresas maiores). Sempre validar licença e manutenção antes.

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
| 2026-12-21 | Modbus com implementação própria; FluentModbus só nos testes | NModbus parado em alpha; FluentModbus sem release desde 03/2025; precisamos de timeout por requisição, tráfego, divisão de blocos e fila serial. O servidor FluentModbus valida o driver de forma independente |
| 2026-12-21 | Endereço Modbus em texto (`HR:100@CDAB`, `40101`) no campo `Address` | Sem migração de banco; formato familiar a integradores; validado no Core |
| 2026-12-21 | Escrita: permissão + escrita liberada na Application; motor confere de novo | Defesa em profundidade (o pipe ainda não autentica o usuário) |
| 2026-12-21 | Protocolo do pipe v2 (comando Write) | Versão explícita evita interface e serviço de etapas diferentes conversando errado |

## Progresso

- [x] **Etapa 1** — fundação, login, interface, cadastro de dispositivos/variáveis, simulador,
  motor de aquisição, monitoramento, painel, diagnósticos, configurações, testes, CI.
- [x] **Etapa 2** — serviço do Windows + Named Pipes (coleta sem a interface aberta).
- [x] **Etapa 3** — Modbus TCP e RTU, agrupamento, ordem de bytes, escrita controlada, tráfego.
- [x] **Etapa 4** — MQTT: broker interno, brokers externos, driver JSON, explorer, criação automática
  de variáveis, republicação com proteção contra loop.
- [x] **Etapa 5** — armazenamento: histórico local com políticas e retenção, bancos externos (SQL Server,
  MySQL, MariaDB, PostgreSQL), buffer offline, tabelas personalizadas, prévia de estrutura, pacote ZIP.
- [x] **Etapas 6 a 9** — histórico, dashboards, alarmes, usuários, relatórios, variáveis calculadas,
  licenciamento e teste de carga (detalhes em [docs/Roadmap.md](docs/Roadmap.md)).
- [x] **Etapa 10** — Rockwell EtherNet/IP (libplctag), API REST somente leitura, gateway Linux (systemd).
  S7 e OPC UA avaliados, não implementados.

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

### Evidências da etapa 3

- Build: 0 avisos, 0 erros. `dotnet test`: 137 testes (53 unitários de endereços, conversões/ordem de
  bytes, CRC, quadros e agrupamento; 9 de integração com o servidor FluentModbus via TCP real e via RTU
  em porta serial em memória: tipos, agrupamento, divisão de bloco, escrita + auditoria, queda e volta do
  servidor, teste de conexão, dois escravos na mesma porta, timeout).
- CI no Windows: sobe `tools/CodeControl.ModbusTestServer`, e a interface (motor integrado) e o serviço
  real leem 9 variáveis Modbus, escrevem o setpoint e leem o valor de volta.

### Evidências da etapa 4

- Build: 0 avisos, 0 erros. `dotnet test`: 228 testes (179 unitários, 49 de integração). Novos: tópicos e
  curingas, JsonPath e descoberta de campos, decodificação de payload, formatos de republicação, ACL,
  proteção de segredos; integração com broker MQTTnet real via TCP (autenticação, IPv6 desligado, ACL,
  driver JSON, retidas, timestamps, conexão externa compartilhada, escrita, explorer, republicação,
  recusa de loop) e operações MQTT pelo pipe.
- CI no Windows (motor integrado e serviço real): o teste de fumaça liga o broker com usuário, conecta
  uma conexão "externa" ao próprio broker, publica JSON e texto, confere os valores GOOD
  (23,5 / 1520,4 / OPERANDO / 61,2), a republicação, o explorer e captura as telas MQTT.

### Evidências da etapa 5

- Build: 0 avisos, 0 erros. `dotnet test`: 278 testes (215 unitários, 63 de integração). Novos: políticas de
  gravação, validação de destinos/tabelas, SQL por dialeto; integração com gravação periódica, tabela
  personalizada com prévia e impressão digital, retenção e arquivamento, parar e alertar, capacidade do buffer
  e, com bancos reais, store and forward (offline → online sem duplicar) e tabela externa com `ADD COLUMN`.
- CI: job Linux com SQL Server 2022, MySQL 8.4, MariaDB 11 e PostgreSQL 17 reais; job Windows com o PostgreSQL
  da imagem nos testes e nos dois testes de fumaça (histórico local, tabela personalizada criada só após a
  prévia, envio ao PostgreSQL, telas e editores). O modo serviço roda sobre o pacote ZIP instalado por
  `scripts/install.ps1`.

### Limitações conhecidas

- O pipe aceita só usuários autenticados do Windows da máquina; o serviço confere a permissão do usuário
  do DataHub informado pela interface (etapa 8).
- A interface grava o cadastro direto no `config.db` compartilhado; o serviço apenas recarrega.
- Atualização por polling (500 ms); sem push de eventos.
- Modbus RTU sem teste automatizado em hardware RS-485 real; sem RTU-over-TCP nem ASCII.
- Escrita em bit de registrador não suportada; sem tela de tráfego em tempo real (só contadores e log Debug).
- O serviço confere permissões pelo nome do usuário que a interface informa (sem sessão assinada no pipe).
- MQTT: sessões persistentes e retidas só em memória;
  TLS sem teste automatizado com certificado real; contador de saltos só em MQTT 5; DPAPI no escopo da máquina.
- Armazenamento: sem backup automático do cadastro; alerta de armazenamento ao administrador só na tela/log;
  pacote sem assinatura digital (SmartScreen pede confirmação).
- Históricos: só o histórico local é consultado (não os bancos externos); exportação XLSX limitada a
  1 048 575 linhas (limite do Excel; use CSV ou alinhamento por intervalo).
- Dashboards: sem componente de lista de alarmes; gráfico histórico do dashboard lê só o histórico local.
- Alarmes: alarmes de sistema (banco, MQTT) valem para qualquer banco ou conexão; só o canal e-mail;
  histórico de eventos só local.
- Relatórios programados: PDF só com tabelas (sem gráfico); horários no fuso do computador do serviço.
- Licenciamento: chave pública provisória no repositório (rodar `LicenseTool keygen` antes de vender);
  avaliação reinicia se o `config.db` for apagado.
- Telas futuras aparecem como
  "EM BREVE" com a etapa prevista, sem simular funcionamento.
- O layout da interface ainda não foi validado em monitores de alta densidade (DPI > 150 %).

## Próximos passos

1. Siemens S7 (S7netplus) e OPC UA (UA-.NETStandard), com servidor de teste no CI; integração com o SaaS.
   Instalador MSI e assinatura digital.
2. Lista de alarmes nos dashboards; gráfico no PDF dos relatórios.
3. Backups automáticos do `config.db` (seção 6 da especificação).

## Como retomar

```powershell
dotnet build; dotnet test --solution CodeControl.DataHub.sln
dotnet run --project src/CodeControl.Desktop -- --data-dir .\dados-dev
# com o motor em processo separado:
dotnet run --project src/CodeControl.Service -- --data-dir .\dados-dev
dotnet run --project src/CodeControl.Desktop -- --data-dir .\dados-dev --runtime service
```

Convenções e passo a passo para novas telas/protocolos: [docs/Development.md](docs/Development.md).
