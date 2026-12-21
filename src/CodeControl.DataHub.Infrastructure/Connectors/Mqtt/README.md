# Conector MQTT (previsto)

Para adicionar: implementar `MqttConnector : ISubscribableConnector` e `MqttConnectorProvider : IConnectorProvider`
(Protocol = Mqtt) e registrar o provider em `DependencyInjection.AddDataHubAcquisition`.
Domain, Application e o supervisor não precisam mudar: o `DeviceWorker` já usa `SubscribeAsync`
quando o conector implementa `ISubscribableConnector`.
