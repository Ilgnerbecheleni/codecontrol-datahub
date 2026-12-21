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
5. **Conexão separada do cadastro, mas dentro do agregado.** Ela tem endpoint e tabela próprios,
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
