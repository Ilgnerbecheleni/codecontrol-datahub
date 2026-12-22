# Banco de dados

## Bancos do produto

| Banco | Arquivo | Etapa | Conteúdo |
|---|---|---|---|
| Configuração | `config/config.db` (SQLite) | 1 | usuários, acessos, auditoria, configurações, dispositivos, variáveis, destinos |
| Histórico local | `history/history.db` (SQLite) | 5 ✅ | séries temporais das variáveis com `StoreHistory = true` e tabelas personalizadas |
| Arquivo | `history/archive/history-archive-AAAAMM.db` | 5 ✅ | registros antigos movidos pela ação "arquivar e excluir" |
| Buffer offline | `buffer/buffer.db` (SQLite) | 5 ✅ | *store and forward* para bancos externos e republicação MQTT |
| Externos | SQL Server, MySQL/MariaDB, PostgreSQL | 5 ✅ | cópia do histórico, configurável por variável (`StorageTargets`) |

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

## Schema atual do cadastro (versão 3)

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

### ExternalDatabases, StorageTables e SchemaChanges (migração 3)
`ExternalDatabases` e `StorageTables` guardam `Id`, `Name`, `NormalizedName` (único), `Enabled`, datas e a
definição completa em JSON (`Definition`), o que evita uma migração a cada campo novo. A senha do banco externo
fica em `ProtectedPassword` dentro da definição (DPAPI de máquina; nunca texto puro, nunca em log).
`SchemaChanges` registra cada alteração de estrutura aplicada (data, destino, tabela, comandos, usuário).
A migração 3 também acrescenta `Variables.StorageSettings` (JSON da política de gravação) e
`MqttPublications.BufferOffline`.

## Histórico local (`history.db`, etapa 5)

| Tabela | Conteúdo |
|---|---|
| `Variables` | `Id INTEGER` (chave curta usada no histórico), `VariableUid` (GUID do cadastro), dispositivo, nome, tipo, unidade |
| `History` | `RecordId INTEGER`, `VariableId INTEGER`, `TimestampUtc` (unix ms), `NumericValue`/`IntegerValue`/`BooleanValue`/`StringValue` (conforme o tipo), `Quality` |
| `HistoryView` (visão) | histórico legível: data UTC em texto, nome da variável, valor e qualidade em texto |
| personalizadas | `RecordId`, `DateTimeUTC` e uma coluna por variável (+ `_Quality` opcional) |

Por que chaves inteiras e unix ms? Num histórico de milhões de linhas, um `INTEGER` de 8 bytes em vez de um
GUID em texto de 36 reduz o arquivo e o índice pela metade, e comparar números é mais barato que comparar
datas em texto. A visão `HistoryView` existe para quem abre o arquivo no DB Browser ou no Excel.

O arquivo usa WAL (leitura e gravação simultâneas) e `auto_vacuum = INCREMENTAL`: a limpeza libera
páginas aos poucos, sem o bloqueio longo de um `VACUUM` completo, que só roda na hora programada
(padrão 3h) e se as páginas livres passarem do percentual configurado.

### Retenção e limites (seção 15)
- Por variável: dias de retenção e máximo de registros (em branco = segue o global).
- Globais: dias, tamanho máximo do arquivo, máximo de registros e espaço livre mínimo no disco.
- Ação ao atingir um limite: excluir os mais antigos (em lotes), arquivar e excluir (copia para o arquivo do
  mês, confere quantidade e soma das chaves e só então exclui) ou parar de gravar e alertar.
- A limpeza só toca tabelas de histórico: cadastro, usuários e alarmes nunca são apagados.

## Bancos externos e buffer offline (seções 16 e 19)

Toda gravação externa passa pelo `buffer.db` (padrão *outbox*): o gravador só escreve no disco local, e um
encaminhador por destino lê lotes do buffer, grava no banco numa transação e **só depois do commit** remove
os registros do buffer. Se o banco cai, nada se perde e a aquisição não percebe: os registros esperam no
disco até o banco voltar, e então são enviados em ordem com limite de registros/s. Cada registro tem um
`RecordId` único, e a inserção é idempotente (`ON CONFLICT DO NOTHING` no PostgreSQL,
`ON DUPLICATE KEY UPDATE` no MySQL/MariaDB, `INSERT … WHERE NOT EXISTS` com `UPDLOCK, HOLDLOCK` no SQL Server):
se a conexão cair entre o commit e a remoção do buffer, o reenvio não duplica.

> Em TS, seria como uma fila persistida (ex.: BullMQ com Redis) entre a aplicação e o banco: o `await`
> da gravação externa nunca está no caminho da leitura do equipamento.

Buffer cheio: descartar os mais antigos ou recusar os novos, sempre contados e registrados em log. Registros
mais velhos que a retenção do buffer também são descartados com registro. Nada some em silêncio.

### Estrutura no banco externo
Tabelas `Variables` e `History` (nomes configuráveis) e as tabelas personalizadas do destino. **Verificar
estrutura** compara o esperado com o `INFORMATION_SCHEMA` e mostra os comandos (`CREATE TABLE`,
`ALTER TABLE … ADD`, índices). Aplicar exige a impressão digital da prévia vista: se a estrutura mudou
desde então, nada é executado. Colunas existentes nunca são alteradas nem removidas; um tipo incompatível
vira aviso de conflito para ajuste manual.

## Integridade e backup

- **Configurações → Verificar integridade** executa `PRAGMA quick_check`.
- O aplicativo **nunca** apaga ou recria um banco existente. Backups automáticos do cadastro ainda não
  foram feitos (pendência da etapa 5, ver Roadmap); até lá, copie a pasta `config` com o serviço parado.
