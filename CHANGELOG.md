# Changelog

Formato baseado em [Keep a Changelog](https://keepachangelog.com/pt-BR/1.1.0/); versões seguem
[SemVer](https://semver.org/lang/pt-BR/).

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
