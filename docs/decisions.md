# Decisões de design

## Etapa (a): domínio e cadastro

1. **Device é a raiz do agregado.** Variáveis e conexão só mudam através dele
   (construtores e mutadores `internal`/`private`). Assim as regras "nome de variável único"
   e "endereço compatível com o protocolo" não têm como ser contornadas.
2. **Result em vez de exceção para regra de negócio.** Falhas esperadas (validação, não encontrado,
   conflito) voltam como `Result` com uma lista de `Error`. Exceção fica para bug. A lista permite
   reportar todos os problemas de uma vez e a API vai mapear `ErrorKind` para 400/404/409.
3. **IDs fortemente tipados** (`DeviceId`, `VariableId` como `record struct`). Em TypeScript um id
   é só `string`; aqui o compilador impede passar um id de variável onde se espera um de device.
   São GUID v7, ordenados por tempo, bons para índices.
4. **Objetos de valor com fábrica `Create`** (`Scaling`, `ModbusAddress`, `MqttTopicAddress`,
   `ModbusTcpConnectionSettings`...). O construtor é privado: um objeto inválido não chega a existir.
5. **Conexão separada do cadastro, mas dentro do agregado.** Ela tem endpoint e coluna JSON próprios,
   mas o Device precisa dela para validar endereços (endereço inicial e função padrão do Modbus)
   e para permitir a ativação.
6. **Cadastrar nunca conecta.** Todo device nasce `Inactive`. `Activate()` exige conexão e ao menos
   uma variável. O supervisor de aquisição (etapa b) só olha devices ativos.
7. **Protocolo imutável.** Trocar o protocolo invalidaria todos os endereços; é mais seguro criar outro device.
8. **Validação em duas camadas.** O domínio valida o que só depende do próprio agregado.
   A Application valida o que envolve outros agregados (nome de device único, via repositório).
9. **Segredos fora do cadastro.** `CredentialRef` guarda só o *nome* do segredo
   (ex.: `MQTT_PLANTA1_PASSWORD`), resolvido de variável de ambiente em tempo de execução.
10. **Sem MediatR.** Os casos de uso são métodos de um serviço injetado (`DeviceCatalogService`).
    Menos indireção e a licença do MediatR passou a ser comercial.
11. **Testes:** xUnit v3 + Shouldly + NSubstitute. Na Application usamos um repositório fake em memória
    (com estado) e NSubstitute só para verificar se `SaveChangesAsync` foi chamado.

### Regras de endereço Modbus

- Coils/DiscreteInputs só leem bits: tipo precisa ser `Bool`.
- Escrita só em Coils ou HoldingRegisters.
- `String` exige `StringLength` (2 caracteres por registrador); outros tipos não aceitam.
- Endereço efetivo = endereço inicial da conexão + offset da variável. O último registrador
  (considerando 2 registradores para Int32/Float32) não pode passar de 65535.
- Escala/offset só para tipos numéricos.

## Etapa (b): conector Modbus TCP

1. **Portas na Application, implementação na Infrastructure.** `IDeviceConnector`, `ISubscribableConnector`,
   `IConnectorProvider` e `IDeviceConnectorFactory` ficam em `Application/Abstractions`. O FluentModbus só aparece
   na Infrastructure.
2. **Um provider por protocolo + factory por dicionário.** Adicionar MQTT é criar `MqttConnectorProvider` e
   registrá-lo no DI. A factory, o supervisor e o domínio não mudam (princípio aberto/fechado).
3. **Polling e assinatura no mesmo worker.** Se o conector implementa `ISubscribableConnector`, o worker consome
   `SubscribeAsync` (`IAsyncEnumerable`, o equivalente ao `for await` do JS); senão, faz polling com `PeriodicTimer`.
4. **Snapshots imutáveis.** Cada worker roda numa Task própria e recebe um `DeviceSnapshot` (cópia imutável), nunca a
   entidade mutável. A igualdade por valor do snapshot é o que o supervisor usa para saber se precisa reiniciar o worker.
5. **Isolamento por device.** Cada `DeviceWorker` captura todas as exceções dele: falha de conexão, de leitura, de
   driver ou do consumidor (ingestor). Um device com problema vira `Reconnecting`/`Faulted` e os outros seguem.
6. **Backoff exponencial com jitter e limite.** `base × 2^(n−1)`, com teto e ±20% de jitter (evita que 50 devices
   reconectem no mesmo instante). Depois de `MaxReconnectAttempts`, o device fica `Faulted` e tenta de novo após
   `FaultedCooldown`.
7. **Qualidade em vez de exceção.** Timeout → `Quality.Timeout` e reconexão (o request/response pode ter
   dessincronizado). Exceção Modbus do device (ex.: endereço ilegal) → `Quality.Bad` só naquele bloco, conexão mantida.
   Float NaN no registrador → `Bad`.
8. **Leitura em blocos.** `ModbusReadPlanner` junta registradores próximos (respeitando 125 registradores ou 2000 bits
   por requisição), reduzindo o número de round-trips.
9. **Codec puro.** `ModbusValueCodec` decodifica/encoda tipos (incluindo ordem de palavras para 32 bits) e aplica a
   escala inversa na escrita, com checagem de faixa. É testado sem rede.
10. **Tempo injetável.** Worker e backoff usam `TimeProvider`; os testes usam `FakeTimeProvider` e avançam o relógio,
    sem esperar segundos reais.
11. **Reconciliação.** O `AcquisitionHostedService` reconcilia o cadastro com os workers na partida, a cada mudança
    (`IDeviceChangeNotifier`, chamado pelo `DeviceCatalogService`) e a cada `ReconcileInterval`.

### Testes

- Application: backoff (crescimento, teto, jitter), supervisor/worker com conector fake (polling por intervalo,
  reconexão, Faulted + cooldown, erro de leitura, device com falha não afeta os outros, protocolo sem conector,
  reconciliação e escrita).
- Infrastructure: codec, planner, factory e integração contra um servidor Modbus TCP real em processo
  (tipos mistos, escrita, endereço ilegal, servidor que não responde → Timeout, ninguém escutando).

## Etapa (c): DataHub, barramento, cache e buffer

1. **`DataHubService` implementa `IReadingIngestor`.** É a porta de entrada que os workers já usavam na etapa (b):
   normaliza, atualiza o cache e publica. Os workers não sabem que existe barramento ou banco.
2. **Normalização tolerante, mas estrita no tipo.** O conector entrega o valor bruto; o `ReadingNormalizer`
   converte para o tipo declarado (aceita "12.5" em texto para Float32, "on"/"1" para Bool) e aplica a escala.
   Valor incompatível (fração em Int32, 40000 em Int16, texto inválido) vira `Bad`, nunca exceção.
3. **Barramento com `System.Threading.Channels`, uma fila por consumidor (fan-out).** Um consumidor lento não atrasa
   os outros nem a aquisição. Fila cheia descarta o mais antigo *daquele consumidor* e conta os descartes: preferimos
   perder um ponto antigo a travar a coleta de todos os devices.
4. **Cache atualizado direto pelo DataHub.** Não é um consumidor do barramento, para a API sempre ver o valor mais
   recente mesmo com filas cheias. `Stale` é calculado na consulta (`StaleFactor × intervalo do device`).
   Uma leitura ruim atualiza a qualidade, mas mantém o último valor bom visível.
5. **Gravação em lote.** `BatchingReadingWriter` grava quando junta `MaxSize` leituras ou quando a mais antiga do
   buffer passa de `FlushInterval`. Com o banco fora, segura as leituras e tenta de novo com backoff, até `MaxPending`
   (acima disso descarta as mais antigas e registra). No desligamento faz um flush final.
6. **`IReadingRepository` definida agora, implementada na etapa (d).** O writer foi testado com um repositório fake.

### Testes

- Normalizer: escala/offset, faixas de inteiros, texto → número/bool, qualidade ruim passa sem valor, timestamp do device.
- DataHubService: normaliza, publica e atualiza o cache; ignora variável desconhecida.
- BatchingReadingWriter (relógio falso): flush por tamanho, flush por tempo, retry com banco fora, descarte acima do
  limite, flush final no desligamento.
- Infrastructure: fan-out do barramento, descarte só no consumidor lento, cache com Stale e preservação do último valor.

## Etapa (d): persistência SQLite e PostgreSQL

1. **Um DbContext, dois providers, escolhidos só por configuração.** `DataHub:Persistence:Provider` = `Sqlite`
   (padrão, arquivo `data/datahub.db`) ou `Postgres`, com `ConnectionString`. Para Postgres a connection string vem de
   variável de ambiente (`DataHub__Persistence__ConnectionString`), nunca do appsettings versionado.
2. **Migrations em um assembly por provider** (`Migrations.Sqlite` e `Migrations.Postgres`), que é a abordagem
   recomendada pelo EF Core quando os tipos de coluna diferem. Cada um tem sua `IDesignTimeDbContextFactory`.
   Na partida, o `DatabaseInitializer` aplica as migrations (configurável) e liga o modo WAL no SQLite.
3. **Mapeamento sem atributos no domínio.** Tudo via `IEntityTypeConfiguration`: IDs tipados com conversores,
   campos privados (`_variables`, `_metadata`) mapeados por nome, conexão e endereço como JSON (formato próprio da
   Infrastructure, recriado pelas fábricas do domínio na leitura), escala como *complex type* (duas colunas).
   O domínio só ganhou construtores privados sem parâmetros para o EF.
4. **Nome único sem diferenciar maiúsculas nos dois bancos.** Coluna `NormalizedName` (preenchida no `SaveChanges`) com
   índice único. A Application checa antes (mensagem amigável) e o índice garante mesmo em corrida.
5. **Leituras num modelo de persistência próprio (`ReadingRow`)** com Id sequencial, colunas por tipo de valor e datas em
   UTC (`DateTime`, porque o SQLite não compara `DateTimeOffset` em consultas). Índices em
   (DeviceId, VariableId, ReceivedAt) para consultas por período e em ReceivedAt para a retenção.
6. **Repositório de leituras seguro como singleton.** Usa `IDbContextFactory` (um DbContext curto por operação), porque
   quem chama é o consumidor em background. Inserção em lote com detecção de mudanças desligada.
7. **Retenção em lotes.** `RetentionHostedService` roda a cada `RunEvery` e apaga leituras com mais de `Days` dias em
   lotes de 10 mil (`ExecuteDeleteAsync`), para não segurar locks longos.

### Testes

- A mesma bateria roda contra **SQLite real** (arquivo temporário) e **PostgreSQL real** (Testcontainers, `postgres:17-alpine`):
  round-trip do device com variáveis, conexão e metadados; nome único sem diferenciar maiúsculas; índice único;
  alterar/remover variável e exclusão em cascata; gravação em lote e consulta por período e variável; limite;
  retenção apaga só o que é antigo. Sem Docker, os testes de Postgres são pulados.
- Seleção de provider só por configuração; `RetentionService` calcula o corte certo e respeita `Enabled`.
