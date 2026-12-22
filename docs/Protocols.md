# Protocolos

Todo protocolo é um **driver** que implementa `IProtocolDriver` (projeto `Runtime`). O motor de
aquisição não conhece detalhes de protocolo: ele pede ao `IProtocolDriverRegistry` um driver para o
dispositivo, chama `ConnectAsync`, depois `ReadAsync` para o lote de variáveis vencidas, e trata
falhas com reconexão e backoff.

```csharp
public interface IProtocolDriver : IAsyncDisposable
{
    bool IsConnected { get; }
    Task ConnectAsync(CancellationToken ct);
    Task DisconnectAsync(CancellationToken ct);
    Task<IReadOnlyList<DriverReadResult>> ReadAsync(IReadOnlyList<Variable> variables, CancellationToken ct);

    // Membros com implementação padrão (etapa 3): só os protocolos que precisam sobrescrevem.
    bool HandlesRequestTimeouts => false;
    Task WriteAsync(Variable variable, VariableValue rawValue, CancellationToken ct) => throw new NotSupportedException(...);
}
```

> **Comparação com TS:** os membros com corpo dentro da interface ("default interface members") lembram
> uma interface TS combinada com uma classe base: o simulador não precisa implementar escrita, e o
> compilador continua garantindo que todo driver tem `ReadAsync`.

Cada `DriverReadResult` traz o valor **bruto** (antes da escala) ou o erro daquela variável. Escala,
conversão de tipo, deadband e qualidade são aplicadas depois, pelo motor, **igual para todos os
protocolos**.

| Protocolo | Situação | Projeto |
|---|---|---|
| Simulador | ✅ Etapa 1 | `CodeControl.Runtime/Simulator` |
| Modbus TCP | ✅ Etapa 3 | `CodeControl.Protocols.Modbus` |
| Modbus RTU (serial) | ✅ Etapa 3 | `CodeControl.Protocols.Modbus` |
| MQTT (cliente e broker integrado) | ✅ Etapa 4 | `CodeControl.Protocols.Mqtt` |
| Variáveis calculadas | ✅ Etapa 8 | `CodeControl.Runtime/Calculated` |
| Rockwell EtherNet/IP (ControlLogix, CompactLogix, Micro800) | ✅ Etapa 10 | `CodeControl.Protocols.Rockwell` |
| Siemens S7 | Avaliado (S7netplus, MIT), não implementado | — |
| OPC UA cliente/servidor | Avaliado (UA-.NETStandard, MIT), não implementado | — |

O formulário de dispositivo lista apenas os protocolos com driver registrado: nenhum botão finge uma
comunicação que não existe.

## Simulador (etapa 1)

Gera dados **claramente identificados como simulados** (protocolo "Simulador", endereço exibido como
`sim:<sinal>`). Serve para validar cadastro, aquisição, qualidade e telas sem hardware.

### Configuração do dispositivo simulado

| Campo | Efeito |
|---|---|
| Taxa de falha de comunicação (%) | Probabilidade de cada ciclo de leitura perder a comunicação → dispositivo entra em reconexão e as variáveis ficam DISCONNECTED. |
| Atraso de resposta (ms) | Atraso artificial (0 a 10 000 ms) para simular equipamento lento e testar timeout. |

### Sinais por variável

| Sinal | Comportamento |
|---|---|
| Aleatório | Valor uniforme entre mínimo e máximo a cada leitura. |
| Senoide | Oscila entre mínimo e máximo com o período configurado. |
| Rampa | Sobe do mínimo ao máximo ao longo do período e recomeça. |
| Pulso | Alterna entre mínimo e máximo a cada meio período (onda quadrada; útil para booleanos). |
| Contador | Incrementa a cada leitura e volta ao mínimo ao passar do máximo. |
| Constante | Sempre o valor mínimo (útil para setpoints). |

Cada variável também tem **taxa de falha (%)**: leituras que falham individualmente com qualidade
BAD, sem derrubar o dispositivo.

### Teste de conexão

O botão **Testar conexão** (tela Dispositivos) conecta com o driver do dispositivo, lê as variáveis
habilitadas uma vez, mede o tempo e mostra o resultado — sem iniciar a aquisição contínua.

## Modbus TCP e RTU (etapa 3)

Projeto `CodeControl.Protocols.Modbus`, registrado com `services.AddModbus()` no serviço e na interface.

### Por que implementação própria do protocolo

Avaliamos FluentModbus (MIT, última versão 5.3.2 em 03/2025) e NModbus (MIT, só versões *alpha* desde
2023). Optamos por implementar o protocolo (cerca de 1.200 linhas com comentários, funções 01–06, 15 e 16), porque:

- é uma especificação pequena e estável, e o produto precisa controlar detalhes que as bibliotecas
  escondem: timeout por requisição com cancelamento real, contadores de tráfego, divisão automática
  de blocos, fila única por porta serial compartilhada e mensagens de erro em português;
- evita uma dependência de produção com manutenção incerta (regra "não criar dependências desnecessárias").

Para não validar o driver contra ele mesmo, os testes de integração usam o **servidor** do FluentModbus
(uma implementação independente), só no projeto de testes e na ferramenta `tools/CodeControl.ModbusTestServer`.
A única dependência nova do produto é `System.IO.Ports` (Microsoft, MIT), para a porta serial.

> **Comparação com TS:** é como escrever o próprio cliente de um protocolo binário com `Buffer` e
> `DataView` em vez de puxar um pacote do npm pouco mantido. Em C#, `BinaryPrimitives` e `Span<byte>`
> fazem o papel do `DataView`, sem alocar a cada leitura.

### Endereços das variáveis

No editor de variável, o campo **Tipo de registrador** (`03 - Holding Register`, `04 - Input Register`,
`01 - Coil`, `02 - Discrete Input` ou `Numeração Modicon`) monta o prefixo sozinho: o usuário digita só o
número (`7` com Holding vira `HR:7`). Um número puro é sempre o offset direto (começa em 0); `40101` só é
lido como Modicon com a opção "Numeração Modicon". A linha de informação mostra a função, os registradores e
o equivalente Modicon antes de salvar. As formas abaixo continuam valendo (um texto com prefixo é gravado
como está):

| Forma | Exemplo | Significado |
|---|---|---|
| Área + offset (começa em 0, como no protocolo) | `HR:100`, `IR:0`, `CO:5`, `DI:2` | Holding register, Input register, Coil, Discrete input |
| Modicon (começa em 1) | `40101`, `300001`, `00006`, `10003` | `4xxxxx` = HR, `3xxxxx` = IR, `0xxxxx` = CO, `1xxxxx` = DI |
| Bit de registrador | `HR:10.3` | Bit 3 (0 a 15) do registrador, lido como Booleano |
| Texto | `HR:200#10` | 10 registradores = 20 caracteres (para o tipo Texto) |
| Ordem de bytes própria | `HR:3@CDAB` | Sobrescreve a ordem padrão do dispositivo |

O editor de variável mostra, enquanto se digita, a interpretação do endereço (função, registradores
ocupados e número Modicon) ou o erro. Regras validadas: bobinas/entradas só como Booleano; Data/hora não
é tipo nativo do Modbus; escrita só em bobinas e holding registers.

### Tipos e ordem de bytes

Int16/UInt16/Byte ocupam 1 registrador; Int32/UInt32/Float32, 2; Int64/UInt64/Float64, 4. Para valores
de mais de um registrador, a ordem é configurável por dispositivo e por variável:

| Ordem | Registradores de 123,456 (Float32 = `42 F6 E9 79`) | Onde aparece |
|---|---|---|
| ABCD | `42F6 E979` | Padrão Modbus (big-endian) |
| CDAB | `E979 42F6` | Muitos CLPs e medidores (palavras invertidas) |
| BADC | `F642 79E9` | Bytes invertidos em cada registrador |
| DCBA | `79E9 F642` | Little-endian completo |

### Agrupamento de leituras

Variáveis da mesma área são lidas no **menor número de requisições**: endereços contíguos, ou com
buracos de até *N* registradores ("Agrupar endereços com intervalo de até", padrão 10), entram no mesmo
bloco, até o limite de registradores por requisição (padrão e máximo do protocolo: 125). Ex.: 20 variáveis
Float32 em HR:0 a HR:39 = **uma** leitura de 40 registradores.

Se o equipamento recusar um bloco com *endereço inexistente* (exceção 02) ou *valor inválido* (03), o
driver lê aquelas variáveis uma a uma, marca BAD só a que não existe e **lembra** disso nos ciclos seguintes.

### Erros, timeouts e reconexão

- **Exceção do equipamento** (ele respondeu recusando): só as variáveis do pedido ficam BAD, com a
  mensagem traduzida (ex.: "endereço inexistente (código 2)"). O dispositivo continua conectado.
- **Timeout ou erro de E/S** (sem resposta, cabo, CRC inválido): perda de comunicação; o motor marca as
  variáveis como DISCONNECTED e reconecta com backoff, como em qualquer protocolo.
- O timeout do dispositivo vale **por requisição** (um ciclo pode ter várias).
- TCP: respostas atrasadas de um pedido anterior (id de transação antigo) são descartadas.

### Modbus RTU e portas compartilhadas

Vários escravos (dispositivos) podem usar a mesma porta COM: o DataHub abre a porta **uma vez** e usa
uma **fila única** (uma transação por vez no barramento RS-485). Todos os dispositivos da porta devem ter
a mesma velocidade, paridade e bits; configuração divergente é recusada com mensagem clara. O fim de cada
resposta é detectado pelo tamanho esperado da função (não depende da temporização do Windows), e o
silêncio de 3,5 caracteres entre quadros é respeitado.

### Diagnóstico de tráfego

Cada dispositivo Modbus informa requisições, respostas, timeouts, exceções e bytes enviados/recebidos
(tela **Diagnósticos**, coluna "Req · timeout · exc", com detalhes no tooltip). A opção "Registrar o
tráfego" do dispositivo grava cada quadro em hexadecimal no log em nível Debug.

### Escrita controlada

Só para variáveis com **"Permitir escrita no equipamento"** marcada no cadastro (toda variável nasce
somente leitura), por usuário com a permissão `WriteValues` (hoje, Administrador e Engenheiro; cadastro de usuários na etapa 8). O operador digita o valor de engenharia,
marca a confirmação e o valor é convertido para bruto (escala inversa), validado contra a faixa do tipo e
enviado pelo **motor** (funções 05, 06 ou 16). O motor confere de novo, no cadastro, se a variável aceita
escrita. Toda tentativa vai para a auditoria (valor anterior, novo e resultado). Escrita em bit de
registrador (`HR:10.3`) é recusada, porque exigiria ler, alterar e regravar o registrador sem atomicidade.

### Servidor de teste

`dotnet run --project tools/CodeControl.ModbusTestServer -- --port 1502` sobe um escravo Modbus TCP
(unidade 1) com valores que variam. Mapa: `HR:0` Int16 temperatura×10, `HR:1` Float32 pressão (ABCD),
`HR:3` Float32 vazão (CDAB), `HR:10` contador, `HR:20#5` texto `TESTE-01`, `HR:100` Float32 setpoint
gravável, `CO:0` bomba, `DI:0` alarme, `IR:0` tensão. É uma ferramenta de desenvolvimento, não faz
parte do produto.

## MQTT (etapa 4)

Biblioteca: **MQTTnet 5.2** e **MQTTnet.Server 5.2** (MIT, .NET Foundation, publicadas para net10.0;
`MQTTnet.Server` não traz outras dependências). Tudo roda no motor (serviço ou integrado): a interface
só consulta e pede operações pelo pipe (`RuntimeCommand.Mqtt`, protocolo v3).

### Broker interno

- **Desligado por padrão**, escutando só em `127.0.0.1:1883`. Expor em outro IP (ou `0.0.0.0`) é uma
  escolha explícita, com confirmação na tela e aviso enquanto estiver sem TLS.
- **Autenticação obrigatória**: anônimo desabilitado por padrão; habilitar o broker sem usuários e sem
  anônimo é recusado. Senhas dos usuários do broker só como hash PBKDF2 (mínimo 8 caracteres).
- Permissões por usuário e por filtro de tópico (publicar / assinar); anônimo, se ligado, só assina.
- TLS opcional (porta 8883) com certificado PFX fornecido pelo administrador; senha do PFX protegida
  (DPAPI). Opção de desligar a porta sem TLS.
- Limite de conexões, tamanho máximo de mensagem, retenção ligável, sessões persistentes (em memória).
- O client ID `codecontrol-datahub` é reservado ao próprio DataHub (consumidores internos não usam TCP).
- Tela **Broker MQTT**: estado, endereço `mqtt://ip:porta` com botão de copiar, interfaces de rede,
  clientes (client ID, IP, usuário, conexão, atividade, mensagens, bytes) com desconexão confirmada e
  auditada, mensagens/s de entrada e saída, tópicos, tráfego, recusas e últimos erros.

### Conexões externas

- Vários brokers (tela **Comunicação**): host, porta, client ID, usuário, senha, TLS, CA própria,
  certificado do cliente, keep alive, clean session, QoS padrão, reconexão automática, MQTT 5.0 ou 3.1.1.
- **Uma conexão por broker**, compartilhada por todos os dispositivos e republicações (contagem de uso).
- Reconexão com espera progressiva de 1 s a 60 s com variação aleatória; reassina tudo ao reconectar.
- Senhas guardadas com DPAPI (escopo da máquina, para o serviço e a interface lerem) ou AES-GCM com
  chave em `config/secrets.key` fora do Windows. Nunca aparecem em log, auditoria ou tela.
- "Testar" abre um cliente temporário (sem afetar a conexão em uso).

### Variáveis MQTT

- Dispositivo MQTT escolhe o broker interno ou uma conexão externa e o QoS.
- Endereço da variável = tópico assinado (curingas `+` e `#` permitidos).
- Payload simples (texto/número/booleano) ou JSON com caminho: `$.temperatura`, `$.energia.ativa`,
  `$['nome com espaço']`, `$.leituras[0].valor`. Várias variáveis no mesmo tópico: **o JSON é
  interpretado uma vez por mensagem**.
- Conversão de tipos: números aceitam vírgula decimal; booleanos aceitam `true/1/ON/LIGADO/SIM`.
- Campo ausente: BAD ou "mantém o último valor" (opção). Payload inválido: BAD com o motivo.
- Horário de origem opcional (`$.ts`, ISO 8601 ou epoch em s/ms); mensagens fora de ordem são
  descartadas e há idade máxima configurável (descarta retidas antigas).
- Sem mensagem dentro do limite da variável (padrão: 3 × intervalo do dispositivo) → STALE.
- O driver é orientado a eventos (`IProtocolDriver.ReportsOnlyChanges`): o ciclo só publica as
  variáveis que receberam mensagem.

### Escrita

Variável com "Permitir escrita" e tópico de escrita (ou o próprio tópico, se não tiver curingas):
publica uma vez, com permissão `WriteValues`, confirmação e auditoria. Nunca é reenviada após reconexão.

### MQTT Explorer

Árvore de tópicos do broker interno ou de uma conexão externa (assinatura `#` sob demanda, desligada
após 3 min sem uso), busca, payload com JSON formatado, QoS, retida, horário, histórico curto
(20 mensagens por tópico, até 5000 tópicos), publicação manual (confirmação + auditoria) e
**Criar variáveis**: descobre os campos do JSON, mostra o valor convertido de cada um e cadastra os
selecionados de uma vez (tudo ou nada), criando o dispositivo se preciso.

### Republicação (gateway)

Publica variáveis de qualquer protocolo no broker interno ou externo: tópico com `{device}`,
`{variable}` e `{group}`, QoS, retain, periódica / na mudança / ambas, payload valor simples, JSON
por variável, JSON agrupado ou template (`{{value}}`, `{{device}}`, `{{unit}}`, `{{quality}}`,
`{{timestamp}}`…; só substituição de texto, nenhum código é executado).

Proteção contra loop em duas camadas: (1) no cadastro, uma variável MQTT não pode ser republicada no
mesmo broker num tópico coberto pelo filtro que ela assina; (2) em MQTT 5, cada mensagem leva
`x-codecontrol-hops` e `x-codecontrol-origin`, e mensagens que já passaram por 3 DataHubs não são
republicadas. Em MQTT 3.1.1 só vale a camada (1).

Exemplo do JSON por variável:

```json
{"device":"ESP32 Reservatório","variable":"Nível","value":72.4,"unit":"%","quality":"GOOD","timestamp":"2026-12-21T12:00:00.000Z"}
```


## Rockwell EtherNet/IP (etapa 10)

CLPs Allen-Bradley com CIP sobre EtherNet/IP: **ControlLogix** (1756), **CompactLogix** (1769/5069) e
**Micro800** (820/850/870), por nome de tag, como no Studio 5000 ou no CCW.

### Biblioteca

[libplctag](https://github.com/libplctag/libplctag) (C) com o wrapper
[libplctag.NET](https://github.com/libplctag/libplctag.NET) 1.6 (`libplctag` no NuGet). Licença **MPL-2.0**:
uso comercial permitido em produto fechado; só alterações nos próprios arquivos da libplctag teriam de ser
publicadas (não alteramos nenhum). Projeto ativo desde 2012, usado em produção, com Windows, Linux x64/ARM.
Não implementamos o CIP do zero (ao contrário do Modbus) porque o protocolo é grande (Forward Open,
Multiple Service Packet, fragmentação, tipos estruturados) e a libplctag já trata as particularidades de
cada família.

A biblioteca nativa (`plctag.dll` / `libplctag.so`) vem embutida no pacote NuGet. O pacote do DataHub já a
leva extraída (`tools/scripts/Export-PlcTagNative.ps1`) e o driver desliga a reextração a cada execução
(`ForceExtractLibrary = false`), porque a pasta do programa não tem permissão de escrita.

### Dispositivo

| Campo | Uso |
|---|---|
| Família | ControlLogix, CompactLogix ou Micro800 |
| IP | Porta Ethernet da CPU ou do módulo (EN2T, EN4TR…) |
| Caminho até a CPU | `porta,endereço`: `1,0` = backplane, slot 0. Não existe no Micro800 |
| Porta TCP | 44818 (padrão EtherNet/IP) |
| Mensagens conectadas | Forward Open reaproveitado entre leituras (recomendado) |

### Endereços das variáveis

| Exemplo | Significado |
|---|---|
| `Velocidade` | tag global (controller scope) |
| `Program:Principal.Nivel` | tag de programa |
| `Contagem[3]`, `Matriz[1,2]` | elemento de matriz (até 3 dimensões) |
| `Motor.Corrente` | membro de UDT/AOI |
| `Status.5` | bit 5 de um inteiro (somente leitura) |

Tipos: BOOL, SINT/USINT (Byte), INT, UINT, DINT, UDINT, LINT, ULINT, REAL, LREAL e STRING. O cadastro
mostra o tipo Logix correspondente enquanto se digita. Se a tag tem menos bytes que o tipo cadastrado
(ex.: INT cadastrado como LREAL), a variável fica BAD com a mensagem "a tag tem 2 byte(s), menos que os 8 do
tipo LREAL", nunca com um valor inventado.

### Leitura, erros e reconexão

Cada variável abre uma tag (uma vez) e reaproveita; as leituras de um ciclo saem juntas e a libplctag as
agrupa no mesmo pacote CIP. Tag inexistente, sem acesso externo ou de tamanho errado = só aquela variável
BAD, com o código original da libplctag entre parênteses (ex.: `ErrorNotFound`). Se **nenhuma** tag
responde por falha de rede (timeout, conexão recusada), o motor marca o dispositivo como sem comunicação e
reconecta com backoff, como nos outros protocolos.

### Escrita

Igual ao Modbus: só variáveis com escrita liberada, por usuário com permissão, com confirmação e auditoria.
A tag precisa de *External Access = Read/Write* no CLP. Escrita em bit de inteiro é recusada (exigiria ler,
alterar e regravar o inteiro sem atomicidade); use uma tag BOOL.

### Testes

`RockwellTests` (unidade, CLP em memória) e `RockwellIntegrationTests` contra o **ab_server**, simulador
ControlLogix/Micro800 do próprio projeto libplctag, compilado do código-fonte (v2.7.3) pelo CI no Windows e
no Linux. Para rodar localmente:

```bash
git clone --depth 1 -b v2.7.3 https://github.com/libplctag/libplctag.git /tmp/libplctag
cmake -S /tmp/libplctag -B /tmp/libplctag/build && cmake --build /tmp/libplctag/build --target ab_server
export CODECONTROL_TEST_AB_SERVER=$(find /tmp/libplctag/build -name ab_server -type f)
dotnet test --project tests/CodeControl.IntegrationTests -- --filter-class "*RockwellIntegrationTests"
```

O teste de fumaça (`--rockwell-test 127.0.0.1:44818`) cadastra um CompactLogix simulado, confere as 5
variáveis GOOD, grava o setpoint e lê de volta, inclusive no serviço instalado em Arquivos de Programas.

## Siemens S7 e OPC UA (avaliação, etapa 10)

| | Siemens S7 | OPC UA |
|---|---|---|
| Biblioteca candidata | [S7netplus](https://github.com/S7NetPlus/s7netplus) 0.20 | [UA-.NETStandard](https://github.com/OPCFoundation/UA-.NETStandard) (OPC Foundation) |
| Licença | MIT | MIT (o repositório trocou o modelo GPL/RCL antigo; conferir a versão adotada) |
| Situação | Não implementado | Não implementado |

Os dois cabem na arquitetura sem mudar o motor (um projeto `CodeControl.Protocols.*` com um
`IProtocolDriverProvider`). Ficaram para a próxima etapa porque precisam de um equipamento ou servidor de
teste independente no CI antes de serem entregues (S7-1200/1500 exigem PUT/GET liberado e blocos sem
"acesso otimizado"; OPC UA exige gestão de certificados), e a regra do projeto é não entregar comunicação
sem teste real.
