# Banco de dados

## Bancos do produto

| Banco | Arquivo | Etapa | Conteúdo |
|---|---|---|---|
| Configuração | `config/config.db` (SQLite) | **1 (atual)** | usuários, acessos, auditoria, configurações, dispositivos, variáveis |
| Histórico local | `history/*.db` (SQLite) | 5 | séries temporais das variáveis com `StoreHistory = true` |
| Buffer offline | `buffer/*.db` (SQLite) | 4/5 | *store and forward* para bancos externos e broker MQTT |
| Externos | SQL Server, MySQL/MariaDB, PostgreSQL | 5 | cópia do histórico, configurável por variável (`StorageTargets`) |

Separar configuração de histórico evita que gravações de alta frequência disputem o arquivo do
cadastro e permite fazer backup do cadastro (pequeno) com frequência.

## Acesso: SQLite + Dapper

- **Microsoft.Data.Sqlite** é o driver oficial (MIT). **Dapper** (Apache 2.0) mapeia o resultado
  de consultas SQL escritas à mão para objetos.
- Os repositórios leem para classes "linha" (`DeviceRow`, `VariableRow`) com tipos simples
  (`string`, `long`, `double`) e convertem para as entidades do domínio. Assim o domínio não
  precisa saber como o SQLite armazena GUIDs ou datas.
- GUIDs são `TEXT`; datas são `TEXT` em ISO-8601 com fuso (`DateTimeOffset.ToString("O")`); booleanos
  são `INTEGER` 0/1; enums são `TEXT` com o nome (legível em qualquer visualizador de SQLite).
- Os IDs são **GUID v7** (`Guid.CreateVersion7()`), que são ordenáveis pelo tempo de criação.

> **Comparação com TS:** Dapper fica entre o `pg`/`better-sqlite3` cru e um ORM como Prisma: você
> escreve o SQL, ele só faz o mapeamento linha → objeto. Escolhemos Dapper (e não Entity Framework)
> porque o cadastro é simples, o SQL fica explícito e o custo em memória/inicialização é mínimo.

### Por que as chamadas rodam em `Task.Run`?

O Microsoft.Data.Sqlite expõe métodos `*Async`, mas internamente eles são **síncronos** (o SQLite é
uma biblioteca embarcada, não há rede). `ConfigDatabase.RunAsync` executa o trabalho no pool de
threads para nunca travar a thread da interface.

### Modo WAL

`PRAGMA journal_mode=WAL` permite que leitores (telas) e o escritor (cadastro) trabalhem ao mesmo
tempo sem bloqueio. Os arquivos `config.db-wal` e `config.db-shm` fazem parte do banco: copie os
três juntos em backups manuais com o aplicativo fechado.

## Migrações

`ConfigDatabaseMigrator` mantém uma lista numerada de scripts. Cada um roda **uma única vez**, em
transação, e fica registrado em `SchemaVersions (Version, Description, AppliedAt)`.

Regras:

- Migrações **nunca apagam dados**; só criam ou alteram estruturas.
- Se o banco estiver numa versão **mais nova** que a suportada pelo executável, o aplicativo recusa
  abrir (evita corromper dados com uma versão antiga do software).
- Para alterar o schema: adicione uma nova entrada no fim da lista (`(2, "Descrição", "SQL")`),
  nunca edite uma migração já publicada.

## Schema atual (versão 2)

### Users
| Coluna | Tipo | Observação |
|---|---|---|
| Id | TEXT PK | GUID v7 |
| UserName / NormalizedUserName | TEXT | normalizado (sem espaços nas pontas, maiúsculas), `UNIQUE` |
| FullName | TEXT | |
| Role | TEXT | Administrator, Engineer, Operator, Viewer |
| PasswordHash | TEXT | `PBKDF2-SHA256$iterações$sal$hash` (Base64) |
| Active | INTEGER | |
| FailedLoginCount / LockedUntil | INTEGER / TEXT | bloqueio após 5 falhas por 5 min |
| CreatedAt / LastLoginAt | TEXT | ISO-8601 |

### AccessLog
`Id`, `Timestamp`, `UserName`, `Success`, `Reason`, `Machine` — todo login, com sucesso ou não.
Índice por `Timestamp`.

### AuditLog
`Id`, `Timestamp`, `UserName`, `Action`, `EntityType`, `EntityId`, `Details` — toda criação,
alteração, duplicação e exclusão de cadastro. Índice por `Timestamp`.

### Settings
`Key`, `Value` — configurações gerais (chave/valor). `mqtt.broker` guarda a configuração do broker
interno em JSON (usuários só com hash PBKDF2; senha do certificado TLS protegida).

### Devices
| Coluna | Observação |
|---|---|
| Id, Name, NormalizedName (`UNIQUE`) | nome único sem diferenciar maiúsculas |
| Description, Manufacturer, Model, Location, GroupName | texto livre |
| Protocol | Simulator, ModbusTcp, ModbusRtu, Mqtt |
| ConnectionSettings | JSON específico do protocolo (simulador: falhas e atraso; Modbus: endereço e serial; MQTT: conexão e QoS) |
| PollingIntervalMs, TimeoutMs, RetryCount, ReconnectIntervalMs | comunicação |
| Enabled, CreatedAt, UpdatedAt | |

### Variables
| Coluna | Observação |
|---|---|
| Id, DeviceId (FK `ON DELETE CASCADE`) | excluir o dispositivo exclui suas variáveis (a tela avisa quantas) |
| Name, NormalizedName | `UNIQUE (DeviceId, NormalizedName)` |
| Description, GroupName, DataType, Address, Unit, Decimals | |
| MinValue, MaxValue | limites de engenharia opcionais |
| AcquisitionIntervalMs, StorageIntervalMs | nulo = padrão do dispositivo |
| ScalingMode, Factor, Offset, RawMin, RawMax, EngineeringMin, EngineeringMax, Deadband | escala |
| StaleTimeoutMs | nulo = `max(3 × intervalo, 2 s)` |
| Enabled, StoreHistory, AllowWrite (padrão 0), AlarmsEnabled | |
| StorageTargets | reservado para a etapa 5 |
| Simulation | JSON do sinal simulado (tipo, mínimo, máximo, período, taxa de falha) |
| ProtocolSettings | JSON específico do protocolo por variável (MQTT: caminho JSON, horário, idade máxima, escrita) — migração 2 |
| CreatedAt, UpdatedAt | |

Índice: `IX_Variables_DeviceId`.

### MqttConnections (migração 2)
Brokers externos: `Name` único, `Host`, `Port`, `ClientId`, `UserName`, `ProtectedPassword` (DPAPI /
AES-GCM, nunca texto puro), TLS (`UseTls`, caminhos da CA e do certificado do cliente,
`ProtectedClientCertificatePassword`, `AllowUntrustedCertificate`), `KeepAliveSeconds`,
`CleanSession`, `Qos`, `AutoReconnect`, `ProtocolVersion` (`V500`/`V311`), `Enabled`, datas.
Excluir é recusado enquanto um dispositivo ou republicação usa a conexão.

### MqttPublications (migração 2)
Republicações: `Name` único, `ConnectionId` (nulo = broker interno), `VariableIds` (lista JSON),
`TopicTemplate`, `Qos`, `Retain`, `TriggerMode`, `IntervalMs`, `Format`, `Template`,
`PublishBadQuality`, `Enabled`, datas.

## Integridade e backup

- **Configurações → Verificar integridade** executa `PRAGMA quick_check`.
- O aplicativo **nunca** apaga ou recria um banco existente. Backups automáticos estão previstos
  para a etapa 5; até lá, copie a pasta `config` com o aplicativo fechado.
