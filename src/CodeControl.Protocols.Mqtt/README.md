# CodeControl.Protocols.Mqtt

MQTT do DataHub (etapa 4), sobre MQTTnet 5.2 (MIT). Roda dentro do motor (serviço ou integrado).

| Classe | Papel |
|---|---|
| `MqttBrokerHost` | Broker interno: autenticação, ACL por tópico, limites, explorer e entrega local sem TCP |
| `ExternalBrokerEndpoint` | Cliente de um broker externo, reconexão com backoff + jitter, TLS |
| `MqttConnectionHub` | Uma conexão por broker, compartilhada (contagem de uso) |
| `MqttDriver` / `MqttDriverProvider` | `IProtocolDriver` orientado a eventos: tópico + caminho JSON |
| `MqttExplorer` / `MqttTopicStore` | Árvore de tópicos e histórico curto por fonte |
| `MqttRepublisher` | Republicação (gateway) com proteção contra loop |
| `MqttRuntimeService` | `IMqttRuntime` + `IHostedService`: liga tudo e recarrega com o cadastro |

Registro: `services.AddMqtt()` (motor) ou `AddMqttProtocolCatalog()` (interface com o motor no serviço).
Detalhes em [docs/Protocols.md](../../docs/Protocols.md#mqtt-etapa-4).
