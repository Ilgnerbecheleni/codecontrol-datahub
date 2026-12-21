# Changelog

Formato baseado em [Keep a Changelog](https://keepachangelog.com/pt-BR/1.1.0/); versões seguem
[SemVer](https://semver.org/lang/pt-BR/).

## [0.4.0-etapa4] — 2026-12-21

### Adicionado
- Projeto `CodeControl.Protocols.Mqtt` com MQTTnet 5.2 (MIT): broker interno, conexões externas,
  driver MQTT, explorer e republicação, registrado no motor com `AddMqtt()`.
- Broker interno desligado por padrão, só em 127.0.0.1, autenticação obrigatória, usuários com hash
  PBKDF2 e permissões por tópico, TLS opcional (PFX), limites de conexões e de tamanho de mensagem.
- Telas **Broker MQTT**, **MQTT Explorer** e **Comunicação** (brokers externos e republicações), com
  editores de conexão, republicação e usuário do broker numa moldura de diálogo única (`IEditorDialog`).
- Variáveis MQTT com caminho JSON, horário de origem, idade máxima, campo ausente e escrita por
  publicação; seções MQTT nos editores de dispositivo e variável, com teste em payload de exemplo.
- "Criar variáveis" no explorer: descoberta dos campos do JSON e cadastro em lote (`VariableService.CreateManyAsync`).
- Republicação com payload valor/JSON/JSON agrupado/template, periódica ou por mudança, e proteção contra loop.
- Senhas de brokers externos e de certificados protegidas com DPAPI (`ISecretProtector`).
- Migração 2 do banco: coluna `Variables.ProtocolSettings` e tabelas `MqttConnections` e `MqttPublications`.
- 91 testes novos (228 no total); o teste de fumaça agora valida MQTT ponta a ponta nos dois modos.

### Alterado
- Protocolo do pipe na versão 3 (comando `Mqtt`).
- `IProtocolDriver.ReportsOnlyChanges` (padrão `false`) para drivers orientados a eventos.
- Menu: Comunicação, Broker MQTT e MQTT Explorer deixam de ser "EM BREVE".

## [0.3.0-etapa3] — 2026-12-21

### Adicionado
- Drivers **Modbus TCP** e **Modbus RTU** (`CodeControl.Protocols.Modbus`), com implementação própria
  do protocolo (funções 01–06, 15, 16), exceções do equipamento traduzidas e timeout por requisição.
- Endereços `HR:`/`IR:`/`CO:`/`DI:` ou Modicon, bit de registrador (`.3`), texto (`#10`) e ordem de bytes
  por variável (`@CDAB`); validação e pré-visualização no editor de variável.
- Ordem de bytes ABCD, CDAB, BADC e DCBA para tipos de 32 e 64 bits.
- Agrupamento automático de leituras contíguas, com divisão quando o equipamento recusa o bloco.
- Portas seriais compartilhadas entre escravos RTU, com fila única por porta.
- Escrita controlada de valores (`ValueWriteService`): escrita liberada no cadastro, permissão
  `WriteValues`, confirmação no diálogo "Escrever valor" e auditoria; comando `Write` no pipe.
- Contadores de tráfego por dispositivo e coluna "Endereço" em Diagnósticos; log de quadros em hexadecimal.
- Campos Modbus TCP/RTU no editor de dispositivo e opção "Permitir escrita" no editor de variável.
- Ferramenta `tools/CodeControl.ModbusTestServer` (escravo Modbus TCP de teste).
- 62 testes novos (137 no total), incluindo integração com servidor Modbus independente via TCP e RTU.

### Alterado
- Protocolo do pipe na versão 2 (interface e serviço precisam estar na mesma versão).
- `IProtocolDriver` ganhou membros com implementação padrão: `HandlesRequestTimeouts` e `WriteAsync`.
- `DeviceRuntimeStatus` informa o endereço do equipamento e o tráfego.

## [0.2.0-etapa2] — 2026-12-21

### Adicionado
- Serviço do Windows `CodeControlDataHub` hospedando o motor de aquisição, com scripts
  `scripts/install-service.ps1` (pasta de dados compartilhada, início automático, reinício em falha)
  e `scripts/uninstall-service.ps1` (preserva os dados).
- Protocolo de comunicação versionado sobre Named Pipes (`RuntimeProtocol`), com ACL local,
  limite de tamanho de mensagem, limite de clientes e desconexão por inatividade.
- `PipeRuntimeClient`: cache local por polling, reconexão automática com backoff, variáveis
  DISCONNECTED e alerta na barra de status enquanto o serviço está indisponível.
- Estado da aquisição persistido pelo serviço e restaurado após reinício.
- Logs do serviço no painel de logs da interface (categoria "Serviço").
- Seleção do motor na interface: `--runtime auto|service|embedded` e `--pipe-name`.
- Cartão "Comunicação com o motor" em Diagnósticos.
- 9 testes de integração do pipe (75 no total); CI instala o serviço real e roda a interface contra ele.

### Alterado
- "Testar conexão" agora é executado pelo motor (no serviço, quando conectado), não pela interface.
- Fechar a interface só pede confirmação quando o motor é o integrado.

## [0.1.0-etapa1] — 2026-12-21

Recomeço do projeto do zero: o código anterior (backend sem interface, com EF Core e FluentModbus)
foi removido e continua disponível apenas no histórico do Git.

### Adicionado
- Solução `CodeControl.DataHub.sln` em camadas (Core, Contracts, Application, Storage,
  Infrastructure, Runtime, Desktop, Service) e projetos reservados para Modbus, MQTT, Alarmes e Relatórios.
- Banco de configurações SQLite (WAL) com migrações versionadas e verificação de integridade.
- Primeira execução com criação do administrador; login com PBKDF2-SHA256 (600 mil iterações),
  bloqueio após 5 tentativas, histórico de acessos e auditoria de alterações.
- Interface WPF (MVVM, CommunityToolkit.Mvvm): janela com barra de título própria, menu, barra de
  comandos, menu lateral recolhível, abas com menu de contexto, barra de status, painel de logs com
  filtros, tema escuro e claro, layout salvo entre sessões, atalhos de teclado.
- Telas: Visão geral (indicadores, tendência, protocolos, dispositivos com problema, eventos),
  Dispositivos (árvore por grupo, detalhes, diagnóstico, variáveis), Variáveis, Monitoramento em
  tempo real (filtros por dispositivo, qualidade e busca), Diagnósticos e Configurações.
- Cadastro de dispositivos: criar, editar, duplicar (com variáveis), habilitar/desabilitar,
  excluir com aviso de impacto, testar conexão.
- Cadastro de variáveis: 12 tipos de dado, escala fator/offset ou linear, limites, deadband,
  intervalos próprios, STALE configurável, pré-visualização da conversão; toda variável nasce
  somente leitura.
- Simulador interno: sinais aleatório, senoide, rampa, pulso, contador e constante; falhas de
  leitura por variável, falhas de comunicação e atraso por dispositivo.
- Motor de aquisição: worker por dispositivo, `Channel` limitado, reconexão com backoff e jitter,
  qualidade (WAITING, GOOD, BAD, UNCERTAIN, STALE, DISCONNECTED, DISABLED), recarga seletiva ao
  alterar o cadastro.
- Logs com Serilog (arquivo diário com rotação + painel em memória).
- Serviço do Windows mínimo (hospeda o motor com início automático).
- 66 testes automatizados (unidade e integração com SQLite real, incluindo fluxo ponta a ponta com
  reinício) e teste de fumaça da interface (`--smoke-test`) executado no GitHub Actions em Windows.
- Documentação: README, PROJECT_CONTEXT, ROADMAP e `docs/`.

### Removido
- Todo o código da versão anterior (projetos, testes e documentação antigos).
