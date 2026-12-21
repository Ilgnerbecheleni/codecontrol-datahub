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
}
```

Cada `DriverReadResult` traz o valor **bruto** (antes da escala) ou o erro daquela variável. Escala,
conversão de tipo, deadband e qualidade são aplicadas depois, pelo motor, **igual para todos os
protocolos**.

| Protocolo | Situação | Projeto |
|---|---|---|
| Simulador | ✅ Etapa 1 | `CodeControl.Runtime/Simulator` |
| Modbus TCP | Etapa 3 | `CodeControl.Protocols.Modbus` |
| Modbus RTU (serial) | Etapa 3 | `CodeControl.Protocols.Modbus` |
| MQTT (cliente e broker integrado) | Etapa 4 | `CodeControl.Protocols.Mqtt` |

O formulário de dispositivo lista apenas os protocolos com driver registrado (nesta versão, só o
Simulador) e avisa em qual etapa chegam os demais — nenhum botão finge uma comunicação que não existe.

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

## Modbus TCP/RTU (planejado — etapa 3)

- Biblioteca candidata: avaliar licença e manutenção antes de adotar (FluentModbus — MIT — e NModbus
  — MIT — são as opções principais).
- Endereçamento por tipo de registrador (coil, discrete input, holding, input), ordem de bytes e de
  palavras configuráveis, agrupamento automático de leituras contíguas, porta serial compartilhada
  entre dispositivos RTU com fila única.
- Escrita só para variáveis com `AllowWrite = true`, por usuário com permissão, com confirmação e
  auditoria.

## MQTT (planejado — etapa 4)

- Biblioteca: MQTTnet (MIT).
- Broker integrado **com autenticação obrigatória** (sem acesso anônimo), clientes externos,
  explorador de tópicos e leitura de payload JSON por caminho.
