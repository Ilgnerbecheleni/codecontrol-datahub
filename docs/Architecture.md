# Arquitetura

Este documento explica **como** o CodeControl DataHub está organizado e **por que**. Ele foi escrito
também como material de estudo: quando uma ideia de C#/.NET tem um equivalente no mundo
JavaScript/TypeScript, a comparação aparece em destaque.

## Visão geral

```
┌──────────────────────────── CodeControl.Desktop (WPF, MVVM) ───────────────────────────┐
│ Views (XAML)  ⇄  ViewModels  ──►  Application (casos de uso)  ──►  Core (domínio)       │
│                     │                         │                                         │
│                     └──── IRuntimeClient ─────┼───────────────┐                         │
└───────────────────────────────────────────────┼───────────────┼─────────────────────────┘
                                                ▼               ▼
                       Storage (SQLite + Dapper)        Runtime (motor de aquisição)
                       Infrastructure (senhas, logs)       ├─ DeviceWorker por dispositivo
                                                           ├─ Channel<AcquiredSample> limitado
                                                           └─ Drivers: Simulador (Modbus/MQTT depois)
```

Regra principal (Clean Architecture): **as dependências apontam para dentro**. O `Core` não conhece
banco, WPF nem protocolos. Ele define *portas* (interfaces como `IDeviceRepository`,
`IPasswordHasher`) que as camadas de fora implementam.

> **Comparação com TS:** é o mesmo princípio de um backend NestJS bem organizado em que o
> "domain" não importa nada de `typeorm` ou `express`. A diferença é que em .NET cada camada é um
> **projeto** (`.csproj`) separado, e o compilador **impede** referências proibidas: se o Core
> tentar usar o Dapper, simplesmente não compila — não depende de disciplina ou de lint.

## Projetos e responsabilidades

| Projeto | Depende de | Responsabilidade |
|---|---|---|
| `Core` | — | Entidades (`Device`, `Variable`, `User`), validadores, `Result`/`Error`, escala de engenharia, conversões, portas de repositório. |
| `Contracts` | Core | Contratos entre interface e motor: `IRuntimeClient`, `VariableSnapshot`, `DeviceRuntimeStatus`, `ILogFeed`. |
| `Application` | Core, Contracts | Casos de uso: `AuthService`, `DeviceService`, `VariableService`, `ValueWriteService` (escrita controlada), sessão do usuário, permissões, auditoria, notificação de mudança de cadastro. |
| `Storage` | Core | SQLite (`ConfigDatabase`), migrações versionadas, repositórios com Dapper. |
| `Infrastructure` | Core, Contracts | PBKDF2, caminhos de dados (`AppPaths`), Serilog + sink em memória para o painel de logs. |
| `Runtime` | Core, Contracts | Motor de aquisição, drivers, simulador, teste de conexão. |
| `Protocols.Modbus` | Core, Runtime | Drivers Modbus TCP e RTU (protocolo, codec de tipos, agrupamento, portas seriais compartilhadas). |
| `Protocols.Mqtt` | Core, Contracts, Runtime | Broker interno, conexões externas, driver MQTT, explorer e republicação (MQTTnet). Implementa `IMqttRuntime`. |
| `Desktop` | todos acima | WPF: janelas, telas, ViewModels, temas. |
| `Service` | Application, Infrastructure, Storage, Runtime, Protocols.* | Serviço do Windows: hospeda o motor, o MQTT e o servidor Named Pipes. |

O `Core` também guarda o que é **regra** do Modbus e não depende de rede ou serial: o formato de
endereço (`ModbusAddress`) e a configuração do dispositivo (`ModbusDeviceSettings`). Assim o editor da
interface e os validadores usam as mesmas regras do driver, sem a interface depender do driver.

## Decisões importantes (e o motivo)

### 1. A interface não fala com equipamentos

Toda leitura passa pelo **motor de aquisição** (`Runtime`). A interface só conhece
`IRuntimeClient` — um contrato com `StartAsync`, `GetVariableSnapshots()`, `GetDeviceStatuses()` etc.

Há duas implementações de `IRuntimeClient`:

- `AcquisitionEngine` (motor integrado): roda no processo da interface. É o modo de
  desenvolvimento e o plano B quando o serviço não está instalado; ao fechar a janela com a
  aquisição ligada, o aplicativo pede confirmação.
- `PipeRuntimeClient` (etapa 2): conversa por **Named Pipes** com o motor hospedado no
  **serviço do Windows**. A coleta continua com a interface fechada.

As telas dependem só do contrato; na troca da etapa 2 os ViewModels só ganharam o que é novo
(estado da conexão), sem mudar a forma de ler valores.

> **Comparação com TS:** é como uma tela React que só conhece um hook `useRuntime()`; hoje ele lê
> de um store local, amanhã de um WebSocket — a tela não percebe.

### 2. Motor de aquisição: um worker por dispositivo + fila limitada

- Cada dispositivo habilitado ganha um `DeviceWorker` (uma `Task` de longa duração) com
  `PeriodicTimer`. Um dispositivo lento ou fora do ar **não atrasa os outros**.
- Leituras viram `AcquiredSample` e entram num `Channel<T>` **limitado** (50 000 posições,
  `DropOldest`). Um consumidor único aplica conversão, escala e qualidade e atualiza o cache de
  snapshots. Se o consumidor atrasar, descartamos amostras antigas e contamos em "descartadas":
  **a leitura dos dispositivos nunca bloqueia**.
- Falhas geram **reconexão com backoff exponencial + jitter** (`BackoffPolicy`), até 1 minuto.
- Ao alterar o cadastro, o motor recebe `ReloadConfigurationAsync`; ele compara uma "impressão
  digital" da configuração de cada dispositivo e **só reinicia os workers que mudaram**.

> **Comparação com TS:** `Channel<T>` é parecido com uma fila assíncrona (como um `ReadableStream`
> com backpressure). A diferença é que em .NET os workers rodam em **threads de verdade** do pool,
> em paralelo — no Node tudo dividiria o mesmo event loop.

### 3. Qualidade do dado

Cada valor carrega `DataQuality`: `WAITING` (nunca lido), `GOOD`, `BAD` (falha de leitura/conversão),
`UNCERTAIN`, `STALE` (sem atualização há mais de `max(3 × intervalo, 2 s)` ou o valor configurado),
`DISCONNECTED` (dispositivo em falha/reconectando) e `DISABLED`. A interface mostra a qualidade
sempre ao lado do valor — um número sem qualidade pode enganar o operador.

### 4. MVVM na interface

- **View (XAML)**: só layout e bindings. O code-behind existe apenas para o que o WPF não expõe por
  binding (ex.: `PasswordBox.Password`, seleção do `TreeView`).
- **ViewModel**: estado e comandos. Usamos o **CommunityToolkit.Mvvm**, que gera o código repetitivo
  com *source generators*: `[ObservableProperty] private string _name;` vira uma propriedade `Name`
  que notifica a tela; `[RelayCommand] private Task SaveAsync()` vira `SaveCommand`.
- **ViewModel-first**: o `ShellViewModel` mantém a lista de abas (`Documents`); cada tipo de
  ViewModel encontra sua View por `DataTemplate` em `MainWindow.xaml`.
- A tela é atualizada por um `DispatcherTimer` de **500 ms** que chama `Refresh()` só na aba
  visível. A frequência visual é **independente** da frequência de aquisição (que pode ser de
  100 ms), então milhares de variáveis não travam a interface. As tabelas usam virtualização.

> **Comparação com TS:** `[ObservableProperty]` faz o papel do `useState` + re-render; o
> `DataTemplate` por tipo é como um `switch` que escolhe o componente pelo tipo do objeto.
> Source generators são parecidos com um plugin do Babel/TS que gera código em tempo de build —
> mas o código gerado é visível no IDE e checado pelo compilador.

### 5. Resultado explícito em vez de exceção para regra de negócio

Validações e regras retornam `Result`/`Result<T>` com `Error(Code, Message, Kind, Field)`.
Exceções ficam para o que é realmente excepcional (disco cheio, banco corrompido). A interface
mostra a mensagem do `Error` ao usuário e marca o campo (`Field`) com problema.

> **Comparação com TS:** é o padrão `{ ok: true, value } | { ok: false, error }` de bibliotecas
> como `neverthrow`, só que com tipos nominais.

### 6. Segurança

- Sem usuário/senha padrão: na primeira execução o próprio operador cria o administrador.
- Senhas com **PBKDF2-SHA256, 600 000 iterações, sal aleatório de 16 bytes** (`Rfc2898DeriveBytes`,
  biblioteca do próprio .NET) e comparação em tempo constante. O formato armazenado inclui o número
  de iterações, permitindo aumentá-lo no futuro sem invalidar senhas antigas.
- 5 falhas seguidas bloqueiam o usuário por 5 minutos; a mensagem de erro é sempre genérica
  ("Usuário ou senha inválidos.") para não revelar quais usuários existem.
- Logins (sucesso e falha) vão para `AccessLog`; alterações de cadastro para `AuditLog`.
  **Senhas nunca vão para logs.**
- Permissões por papel (`Administrator`, `Engineer`, `Operator`, `Viewer`) checadas nos serviços de
  aplicação, não só na interface.
- Toda variável nasce **somente leitura** (`AllowWrite = false`) e duplicar uma variável nunca copia
  a permissão de escrita.

### 7. Host genérico também no WPF

O `App.xaml.cs` monta um `Host` do `Microsoft.Extensions.Hosting` — o mesmo usado em ASP.NET Core e
no serviço do Windows. Assim, DI, logs e serviços de fundo (`IHostedService`) funcionam igual nos
dois executáveis, e os métodos `AddApplication()`, `AddConfigStorage()`, `AddRuntime()` são
compartilhados.

### 8. Gráfico próprio no painel

O painel usa um controle leve (`Controls/TrendChart.cs`, desenhado em `OnRender`). Avaliamos o
ScottPlot.WPF, mas ele traz OpenTK e SkiaSharp — dependência desnecessária para dois gráficos de
tendência. Os gráficos históricos completos (zoom, cursores, exportação) chegaram na etapa 6 com o ScottPlot 5.1 (MIT),
avaliado de novo nessa hora: o tamanho extra se justifica pelo zoom, pan e cursores (ver decisão 12).

### 9. Comunicação interface ↔ serviço (etapa 2)

```
Interface (usuário comum)                      Serviço do Windows (LocalSystem)
PipeRuntimeClient ──Named Pipe "CodeControl.DataHub.Runtime"──► RuntimePipeServer ──► AcquisitionEngine
  cache local ◄── Poll a cada 500 ms (estado, estatísticas, dispositivos, variáveis, logs novos)
```

- **Mensagens**: 4 bytes (tamanho, little-endian) + JSON UTF-8. Toda requisição leva `Version`;
  versão diferente recebe erro explicativo em vez de comportamento indefinido. Mensagens acima de
  16 MB fecham só a conexão daquele cliente. Comandos: `Hello`, `Poll`, `Start`, `Pause`, `Stop`,
  `Reload`, `TestConnection`. Contratos em `CodeControl.Contracts/Ipc/RuntimeProtocol.cs`.
- **Segurança**: o pipe é criado com ACL (SYSTEM e Administradores: controle; Usuários
  autenticados: leitura/escrita; logon de **rede negado**), então ele não é acessível de outra
  máquina. O servidor registra o usuário do Windows de cada conexão. Limite de 8 clientes e
  desconexão por inatividade (2 min).
- **Cache e reconexão**: as telas leem do cache local (nunca bloqueiam esperando o pipe). Se o
  serviço cair, o cliente marca as variáveis como `DISCONNECTED`, mostra o alerta na barra de status
  e tenta de novo com backoff de 0,5 s até 5 s.
- **Estado desejado**: Iniciar/Pausar/Parar são gravados pelo serviço em `Settings`
  (`runtime.desired-state`) e restaurados quando ele reinicia (ex.: depois de um boot).
- **Modo automático**: ao abrir, a interface testa o pipe por 1,5 s. Com resposta, usa o serviço e
  a pasta de dados informada por ele; sem resposta, sobe o motor integrado.

> **Comparação com TS:** é parecido com um front que fala com uma API local por `fetch` + polling e
> guarda o último resultado num store (tipo React Query com `refetchInterval`). A diferença é o
> transporte: Named Pipe é um canal do próprio Windows, sem porta TCP aberta e com permissão por
> usuário, e o C# garante os tipos dos dois lados por compartilhar o mesmo projeto `Contracts`.

### 10. MQTT dentro do motor (etapa 4)

```
Sensores ──TCP──► MqttBrokerHost ──(em processo, sem TCP)──► MqttDriver ──► AcquisitionEngine
Broker externo ◄──► ExternalBrokerEndpoint ◄── MqttConnectionHub (1 conexão por broker, contagem de uso)
AcquisitionEngine ──snapshots──► MqttRepublisher ──► broker interno ou externo
Interface ──pipe (RuntimeCommand.Mqtt)──► MqttRuntimeService (IMqttRuntime)
```

- **Uma abstração, dois destinos**: broker interno e conexões externas implementam `IMqttEndpoint`
  (assinar, publicar, estado). Driver, explorer e republicador não sabem qual dos dois estão usando.
- **Orientado a eventos**: o driver MQTT guarda a última mensagem de cada tópico e o `DeviceWorker`
  só publica o que mudou (`ReportsOnlyChanges`); o "sem mensagem há muito tempo" vira STALE pela regra
  que já existia para todas as variáveis.
- **Regra no Core, rede no protocolo**: tópicos/curingas, `JsonPath`, decodificação de payload,
  formatos de republicação e a regra de loop (`MqttLoopGuard`) estão no `Core`, testados sem rede e
  usados também pelos editores da interface (a prévia do editor roda o mesmo decodificador do driver).
- **Recarga**: o cadastro MQTT muda pelo `MqttConfigurationService` (permissão + auditoria) →
  notificação → `ReloadConfiguration` do motor → evento `ConfigurationReloaded` → o MQTT reaplica
  broker, conexões e republicações (o broker só reinicia se algo da escuta mudou).

> **Comparação com TS:** `IMqttEndpoint` é como uma interface `MessageBus` com duas implementações
> (in-memory e WebSocket) — o código que consome só conhece a interface, e os testes trocam a
> implementação sem mock de rede.

### 11. Armazenamento fora do caminho da aquisição (etapa 5)

O motor entrega cada leitura a `IAcquisitionSampleSink`s (o gravador do histórico é um deles) com uma chamada
que nunca bloqueia: o gravador põe a leitura numa fila limitada (`Channel`) e outra tarefa decide, pela política
da variável, se ela vira registro. A gravação externa nunca é feita direto: tudo vai para o `buffer.db` e um
encaminhador por banco drena esse buffer. Assim, um banco lento ou fora do ar nunca atrasa a leitura do CLP,
e a perda é sempre visível (contadores de leituras perdidas por fila cheia e de descartes do buffer).

> Em TS seria como um `EventEmitter` cujos ouvintes só fazem `queue.push()`; o trabalho pesado roda num
> *worker* separado lendo essa fila.

O gravador não depende do motor (evita dependência circular na injeção de dependência): o serviço de
armazenamento entrega a ele uma função que lê os valores atuais (`Snapshots`), usada pelas tabelas
personalizadas para montar cada linha.

### 12. Históricos: o motor agrega, a interface desenha e exporta (etapa 6)

A consulta vai pelo mesmo `IStorageRuntime` (no modo serviço, pelo pipe v5). O motor faz o trabalho pesado no
SQLite: agrega por intervalo com `GROUP BY TimestampUtc / bucket` (média, mínimo, máximo) para devolver no máximo
~2 000 pontos por variável, e calcula as estatísticas sobre todos os registros brutos. A tela recebe pouco dado e
só desenha (ScottPlot), então 30 dias de leitura a cada segundo não travam a interface.

A exportação segue o padrão "portas e adaptadores": a regra (`HistoryRowAligner`, `HistoryExportService`) fica
na Application e conversa com uma interface `IHistoryTableWriter`; CSV e XLSX são adaptadores na Infrastructure.
Em TypeScript seria como um serviço que recebe `writer: TableWriter` por injeção, e o teste passa um falso.
O alinhamento funciona em fluxo (lê páginas de 20 000 registros e grava linha a linha), sem carregar tudo na
memória. Células sem leitura ficam vazias: nada é interpolado nem repetido (seção 17).

O ScottPlot é um controle com estado (eixos, zoom), por isso o desenho fica no code-behind da view
(`HistoryChartRenderer`), alimentado por eventos do view model. Isso não fere o MVVM: o view model não sabe
de pixels, e a view não tem regra de negócio.

### 13. Alarmes: regra pura no Core, estado e envio no motor (etapa 7)

A decisão "ativa ou não" é uma função pura (`AlarmCondition.ForValue`) e o estado de cada alarme fica num
`AlarmTracker` sem relógio próprio: recebe `now` de fora. Assim os testes avançam o tempo à mão e conferem
atrasos e histerese sem `Thread.Sleep`. Em TypeScript seria uma máquina de estados pura que recebe
`(estado, leitura, agora)` e devolve a transição, como um reducer.

O `AlarmEngine` roda no motor (como o histórico) e só lê a fila de leituras; a interface consulta e reconhece
pelo `IAlarmRuntime` (pipe v6 no modo serviço). Cada transição grava o evento e, na mesma transação, a
notificação na tabela `Outbox` (padrão *transactional outbox*): se o SMTP estiver fora do ar ou o serviço
reiniciar, o e-mail continua na fila e sai depois. O envio fica atrás de `INotificationChannel`; e-mail é o
primeiro adaptador, e Telegram ou webhook entram sem mexer no motor.

### 14. Permissões e variáveis calculadas (etapa 8)

As permissões efetivas são calculadas uma vez, no login (`RolePermissions.Effective`: grupo, se houver; senão
o perfil), e ficam no `AuthenticatedUser`. Os serviços da Application só perguntam `session.Require(...)`.
O serviço do Windows repete a conferência no `PipeAuthorizer`, lendo o mesmo `config.db`: a interface não é
a única barreira. Em TypeScript seria como validar o JWT no back-end mesmo com o botão escondido no front.

A variável calculada é um protocolo como outro qualquer (`CalculatedDriver`): em vez de abrir um socket, lê
os últimos valores do motor e avalia a expressão. Com isso histórico, alarmes, MQTT e dashboards funcionam
sem nenhuma mudança. A expressão vira uma árvore (parser de descida recursiva em `CalculatedExpression`) e
é avaliada nó a nó com uma lista fechada de funções: não há `eval`, reflexão nem compilação de código.

### 15. Relatórios programados (etapa 8)

O `ReportEngine` (CodeControl.Reporting) é um `IHostedService` do motor, como os alarmes. A cada 30 s relê a
tabela Reports do `config.db` (não precisa de "recarregar": mudar um relatório não reinicia a aquisição),
calcula com `ReportPlanner.NextRun` os horários vencidos desde o último atendido (guardado em `reports.db`) e
gera em fila única. O histórico é lido pelo mesmo `IStorageRuntime` das telas: o PDF usa a consulta agregada
(estatísticas sobre os registros brutos e média por intervalo) e o Excel/CSV reaproveita o
`HistoryExportService`. O e-mail não tem SMTP próprio: o módulo de alarmes expõe a fila dele como
`INotificationQueue`, e o anexo é só o caminho do arquivo gravado no outbox. Em TypeScript seria um job
agendado (tipo node-cron) que publica numa fila já existente em vez de chamar o servidor de e-mail direto.

### 16. Licenciamento (etapa 9)

`ILicenseProvider` (Core) tem duas implementações: `LicenseService` no host do motor, que lê
`license.cclic`, confere a assinatura ECDSA com a chave pública embutida e calcula avaliação/FREE; e
`PipeLicenseProvider` na interface em modo serviço, que só pergunta pelo pipe. O motor aplica os limites ao
montar a visão do cadastro (`ApplyLicenseLimitsAsync`): marca como desabilitado só na memória, então nada é
gravado nem apagado. Em TypeScript seria um middleware que lê um JWT assinado offline e corta o excesso na
hora de agendar os jobs, sem mexer no banco.

## Fluxo de inicialização

1. `App.OnStartup` procura o serviço pelo pipe (modo `auto`), resolve a pasta de dados (a do
   serviço, se encontrado), configura o Serilog e monta o host com `PipeRuntimeClient` ou com o
   motor integrado.
2. `ConfigDatabaseMigrator.Migrate()` cria/atualiza o `config.db` (WAL).
3. O host inicia: no modo integrado, o `RuntimeHostedService` prepara o motor (`AutoStart = false`);
   no modo serviço, o cliente começa o polling e a reconexão.
4. Primeira execução → tela de criação do administrador; senão → login.
5. Após login, a `MainWindow` restaura abas, tema e painéis do `layout.json`.
6. Ao fechar: confirmação se a aquisição integrada estiver ativa → salva layout →
   `host.StopAsync()` (modo integrado: para a aquisição; modo serviço: só desconecta, a coleta
   continua) → `Log.CloseAndFlush()`.

## Teste de fumaça da interface

`CodeControl.DataHub.exe --smoke-test <pasta>` executa o fluxo da primeira entrega com uma pasta de
dados temporária, abre todas as telas, salva capturas PNG e falha se houver **erro de binding**,
exceção na interface ou se as variáveis simuladas não ficarem GOOD. O GitHub Actions roda esse teste
em `windows-latest` a cada push (veja `.github/workflows/ci.yml`). Desde a etapa 2 o CI roda o teste
duas vezes: com o motor integrado e com o **serviço real instalado** pelo `install-service.ps1`
(`--data-dir <pasta do serviço> --require-service`), conferindo no fim que o serviço continua
rodando depois que a interface fecha.
