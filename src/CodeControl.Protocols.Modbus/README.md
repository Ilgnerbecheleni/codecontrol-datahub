# CodeControl.Protocols.Modbus

Drivers **Modbus TCP** e **Modbus RTU** (etapa 3), registrados com `services.AddModbus()`.

- `ModbusProtocol.cs` — PDUs (funções 01–06, 15, 16) e exceções do equipamento.
- `ModbusCodec.cs` — registradores ↔ tipos (Int16…Float64, texto, bits) com ordem ABCD/CDAB/BADC/DCBA.
- `ModbusReadPlanner.cs` — agrupamento de leituras contíguas.
- `ModbusTransports.cs` — TCP (MBAP) e contadores de tráfego.
- `ModbusRtu.cs` — RTU (CRC-16), portas seriais compartilhadas com fila única.
- `ModbusDriver.cs` — `IProtocolDriver` comum aos dois transportes.

Detalhes e formatos de endereço: [docs/Protocols.md](../../docs/Protocols.md).
