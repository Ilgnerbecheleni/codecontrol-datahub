# Changelog

Formato baseado em [Keep a Changelog](https://keepachangelog.com/pt-BR/1.1.0/); versões seguem
[SemVer](https://semver.org/lang/pt-BR/).

## [0.10.0-etapa10] — 2026-12-22

### Adicionado
- **Rockwell EtherNet/IP** (ControlLogix, CompactLogix, Micro800) com libplctag.NET 1.6 (MPL-2.0): tags
  globais e de programa, matrizes, membros de UDT, bit de inteiro, todos os tipos atômicos e STRING, escrita
  controlada. Validação do nome da tag ao digitar e mensagens da libplctag em português.
- Testes contra o **ab_server** (simulador da libplctag), compilado pelo CI no Windows e no Linux; teste de
  fumaça com CLP simulado, inclusive no serviço instalado.
- **API REST** somente leitura com token (status, dispositivos, variáveis, histórico), configurada em
  Configurações e aplicada sem reiniciar o serviço. Ver `docs/Api.md`.
- **Gateway Linux**: o serviço roda como unidade systemd (`scripts/linux/install-gateway.sh`), pacote
  `CodeControl.DataHub-Gateway-<versão>-linux-x64.tar.gz` gerado e testado no CI.
- Botão **Testar conexão** no formulário do banco externo: testa os dados digitados antes de salvar (com a
  senha guardada, se o campo ficar em branco), pelo serviço, sem gravar nada. Pipe na versão 9.
- O serviço registra no log a edição da licença e o código da máquina ao iniciar.
- Endereço Modbus simplificado: lista **Tipo de registrador** com o código da função (03 - Holding Register,
  04 - Input Register, 01 - Coil, 02 - Discrete Input, Numeração Modicon) e campo só com o número. Variáveis
  salvas e a sintaxe com prefixo continuam valendo.
- Painel de logs sob demanda: começa sempre fechado e abre pelo item **Logs e eventos** (menu Sistema), pelo
  contador de avisos/erros na barra de status (fica vermelho com erro) ou Ctrl+L.
- A barra de status diz se o serviço do Windows **não está instalado** ou está **instalado mas não respondeu**,
  com um aviso no log explicando o que fazer.
- Instalar/desinstalar esperam o processo do serviço terminar antes de trocar os arquivos (antes podia falhar
  com "acesso negado" a um .dll ainda em uso).
- Avaliação de bibliotecas para Siemens S7 (S7netplus, MIT) e OPC UA (UA-.NETStandard, MIT) em `docs/Protocols.md`
  (adiados a pedido do usuário).

### Alterado
- O pré-lançamento da branch passa a ser publicado por um job próprio, depois que Windows e Linux passam,
  com o ZIP do Windows e o pacote do gateway.

## [0.9.0-etapa9] — 2026-12-22

### Adicionado
- **Licenciamento** (seção 30): edições FREE, STARTER, PROFESSIONAL e ENTERPRISE (limites provisórios),
  avaliação de 30 dias com tudo liberado a partir da primeira execução, depois FREE. Licença offline assinada
  (ECDSA P-256) para o código da máquina; a chave privada nunca entra no executável.
- Validação **no serviço** (pipe na versão 8). Passar do limite não apaga nada: o motor deixa de adquirir só
  os itens mais novos; históricos, relatórios e exportação continuam. O cadastro avisa antes.
- Tela **Licenciamento**: edição em uso, recursos, uso x limites, código da máquina (copiar) e ativação por
  chave ou arquivo `.cclic`. Modo de desenvolvimento (Debug ou `CODECONTROL_LICENSE_MODE=development`).
- `tools/CodeControl.LicenseTool` (keygen, issue, verify, machine) e `docs/Licensing.md`.
- **Teste de carga e de longa duração** `tools/CodeControl.LoadTest`; o CI roda 1.000 variáveis por 3 min.
- Atualização pelo pacote: cópia do `config.db` e da licença em `backups\antes-da-atualizacao-<data>` antes
  de trocar os arquivos.

### Corrigido
- **Cadência de leitura**: o timer do motor variava alguns ms e uma variável de 500 ms era lida a cada ~800 ms
  (no teste de carga, 1.200 leituras/s em vez de 2.000). Vale para todos os protocolos, inclusive Modbus TCP.
- Histórico periódico: uma amostra que chegava poucos ms antes do intervalo era pulada, e o período real
  virava 1,5×. Agora aceita até 5% (máx. 50 ms) de antecipação.

## [0.8.0-etapa8] — 2026-12-22

### Adicionado
- Tela **Usuários** (seção 24): criar, editar, desativar e reativar usuários, redefinir senha (o usuário troca
  no próximo login), desbloquear após tentativas inválidas, alterar a própria senha (menu Arquivo ou na tela).
- **Grupos com permissões granulares**: 15 permissões (ver dados, exportar, dashboards, operar aquisição,
  reconhecer alarmes, escrever valores, dispositivos, variáveis, MQTT, armazenamento, alarmes, configurações,
  usuários, auditoria, relatórios programados). O usuário de um grupo usa as permissões dele no lugar das do perfil padrão.
  Engenheiro agora configura MQTT, alarmes e dashboards; armazenamento e usuários ficam com o administrador.
- O sistema nunca fica sem administrador: não dá para desativar, rebaixar ou tirar "Gerenciar usuários" do
  último usuário ativo que gerencia usuários, nem desativar a si mesmo.
- **Permissões conferidas também no serviço**: cada comando que altera algo (aquisição, escrita, MQTT,
  limpeza/estrutura de banco, reconhecimento e e-mail de teste) é recusado se o usuário informado não existir,
  estiver desativado ou não tiver a permissão.
- **Bloqueio por inatividade** (padrão 15 min, 0 desliga, Ctrl+Shift+L bloqueia na hora): a interface pede a
  senha de novo; a aquisição, o histórico e os alarmes continuam. Trocar de usuário a partir do bloqueio.
- Histórico de acessos e **auditoria** com busca, na tela Usuários. Senhas nunca entram na auditoria.
- **Variáveis calculadas** (seção 27): novo protocolo "Variáveis calculadas"; a expressão vai no lugar do
  endereço. Interpretador próprio e restrito (sem executar código): + − * / % ^, comparações, e/ou/não,
  se(), min, max, media, soma, abs, arred, raiz, pot, piso, teto, limitar, contador() e horimetro().
  Referências [Nome] ou [Dispositivo/Nome]; nomes inexistentes, ambíguos, auto-referência e ciclos são
  recusados ao salvar; excluir, renomear ou mover uma variável usada numa expressão é bloqueado.
  Qualidade propagada: entrada ruim ou ausente deixa o resultado sem valor; STALE vira UNCERTAIN.
  Contador e horímetro guardam o estado em `calculated-state.json`. Calculadas entram no histórico,
  alarmes, dashboards e republicação MQTT como qualquer variável.
- Editor de variável com ajuda da sintaxe, verificação na hora, botão "Verificar expressão" e lista de
  variáveis para inserir.
- **Relatórios programados** (tela Relatórios): escolha até 50 variáveis com histórico, o período (última hora,
  8 h, 24 h, hoje, ontem, 7 dias, semana anterior, mês atual, mês anterior), o formato (PDF, Excel ou CSV), o
  intervalo das linhas e o agendamento (só manual, todo dia, toda semana ou todo mês, num horário). O PDF traz
  mínimo, máximo, média, último valor, registros e % de qualidade ruim por variável e a média por intervalo;
  Excel/CSV trazem uma linha por intervalo com o último valor gravado. Intervalo sem leitura fica vazio.
- Novo módulo **CodeControl.Reporting** no motor (serviço ou modo integrado): gera no horário mesmo com a
  interface fechada, retoma até 3 gerações perdidas quando o serviço volta (as mais antigas ficam no log),
  guarda o histórico de gerações em `reports.db` e apaga, pelo prazo do relatório, só os arquivos que criou.
  Arquivos em `<pasta de dados>\reports\ano\mês`.
- Envio do relatório **por e-mail com anexo** para um grupo de notificação, pela mesma fila persistente dos
  alarmes (novas tentativas e histórico em Notificações). Anexos acima de 15 MB não são enviados (o e-mail
  avisa).
- "Gerar agora" exige a permissão Exportar dados, conferida também no serviço; cadastrar exige a nova
  permissão "Cadastrar relatórios programados" (Administrador e Engenheiro). Tudo na auditoria.
- Migração 6 do `config.db`: colunas `GroupId` e `MustChangePassword` em Users e tabela UserGroups.
  Migração 7: tabela Reports. Protocolo do pipe na versão 7.
- 58 testes novos (410 no total: 306 unitários e 104 de integração).

## [0.7.0-etapa7] — 2026-12-22

### Adicionado
- Módulo **CodeControl.Alarms** no motor (serviço do Windows ou modo integrado): avalia alarmes a cada segundo,
  também com a interface fechada. Recebe as leituras pela mesma fila não bloqueante do histórico, então a
  aquisição nunca espera pelos alarmes.
- 11 tipos (seção 22): muito alto, alto, baixo, muito baixo, estado digital, perda de comunicação, variável sem
  atualização, falha de banco, falha de MQTT, espaço em disco insuficiente e buffer próximo do limite.
- Histerese, atraso de ativação e de normalização, prioridades (Informativo a Crítico), reconhecimento
  obrigatório ou não, mensagem com campos dinâmicos (`{DeviceName}`, `{VariableName}`, `{Value}`, `{Unit}`,
  `{Timestamp}`, `{AlarmName}`, `{Priority}`, `{Limit}`, `{Condition}`, `{State}`).
- Leitura ausente ou com qualidade ruim não ativa nem normaliza alarme de valor (seção 17): o estado fica como
  está até chegar uma leitura válida.
- Histórico de eventos em `alarms/events.db` (ativação, normalização, reconhecimento, usuário, valor, duração),
  retenção de 365 dias. Alarmes ativos sobrevivem ao reinício do serviço e à edição do cadastro; a limpeza
  nunca apaga alarme ativo (seção 15).
- Notificações por e-mail (seção 23) com MailKit 5.2 (MIT): STARTTLS, TLS, automático ou sem criptografia,
  usuário e senha (DPAPI, nunca em log nem na auditoria), remetente, grupos de destinatários, e-mail de teste.
  Fila persistente (outbox) com novas tentativas para falhas temporárias (1, 2, 5, 10, 30, 60 min), limite de
  e-mails por hora (o excedente espera, nada é descartado), intervalo mínimo e repetição enquanto ativo.
  Assunto sem quebras de linha (evita injeção de cabeçalho).
- Telas **Alarmes** (ativos com reconhecimento e comentário, histórico com filtros, cadastro) e
  **Notificações** (SMTP, grupos, envios com situação e último erro, "Reenviar falhas"). Indicador de alarmes
  na barra de status (cor pela maior prioridade não reconhecida), que abre a tela de alarmes.
- Reconhecer exige a permissão de reconhecer alarmes; cadastrar exige a de configurações. Tudo é auditado.
- Pipe interface ↔ serviço na versão 6 (comando de alarmes).
- Teste de fumaça com servidor SMTP de teste local: confere ativação, e-mail entregue aos destinatários,
  reconhecimento, histórico e e-mail de teste. 33 testes novos (352 no total: 259 unitários e 93 de integração).

## [0.6.0-etapa6] — 2026-12-22

### Adicionado
- Tela **Históricos** (seção 20): seleção de variáveis com busca e filtro por dispositivo, períodos rápidos
  (5 min, 15 min, 1 h, 6 h, 24 h, 7 dias, 30 dias) e personalizado, agregação automática ou fixa (1 s a 1 dia) e
  modo "acompanhar em tempo real" (nova consulta a cada 5 s).
- Gráfico com ScottPlot 5.1 (MIT): linha, área, barras e degrau; um eixo Y por unidade (digitais em eixo 0/1);
  zoom pela roda do mouse, arrastar para mover, zoom em área com botão direito, cursor com o valor de cada
  série no horário mais próximo; faixa mínimo–máximo quando agregado (picos não somem); legenda interativa
  (mostrar/ocultar, trocar cor). Intervalos sem registro quebram a linha em vez de ligar pontos distantes.
- Tabela com as primeiras 2 000 linhas alinhadas por horário e estatísticas por variável (registros, mínimo,
  máximo, média, desvio padrão, último valor, tempo ligado, acionamentos, qualidade ruim), calculadas pelo
  motor sobre todos os registros do período.
- Exportação CSV (separador `;`, `,` ou tabulação, BOM UTF-8, proteção contra fórmula), XLSX em fluxo
  (DocumentFormat.OpenXml 3.5, MIT; datas e números reais), PNG do gráfico como está na tela e relatório PDF
  com gráfico e estatísticas. Alinhamento por horário exato ou por intervalo (último valor do intervalo),
  opção de manter ou omitir linhas incompletas e coluna de qualidade. Células sem leitura ficam vazias.
- Gerador de PDF próprio (`SimplePdfWriter`): PDFsharp 6.5 passou para AGPL e QuestPDF é pago para empresas
  maiores, então o relatório usa um escritor mínimo de PDF 1.4 (Helvetica WinAnsi + imagem JPEG).
- Arquivos exportados são gravados como `.parcial` e só renomeados no fim: erro ou cancelamento não deixam
  arquivo pela metade nem apagam um arquivo existente.
- Consulta no motor: agregação por intervalo em SQL (média, mínimo, máximo, contagem e qualidade ruim),
  estatísticas sobre os registros brutos, tempo ligado e bordas de subida das digitais considerando o estado
  anterior ao período, leitura paginada por chave (horário, registro).
- Tela **Dashboards** (seção 21): editor visual com 14 componentes (indicador numérico e digital, gauge,
  barra de progresso, tanque, termômetro, gráfico em tempo real e histórico, tabela de variáveis, texto,
  imagem, indicador de comunicação, horímetro e contador). Arrastar e redimensionar com encaixe de 10 px
  (Alt desliga), setas movem, Delete remove, Ctrl+D duplica, Ctrl+S salva; trazer para frente/enviar para trás.
- Propriedades por componente: título, variável, unidade, casas decimais, faixa mínimo/máximo, tamanho da
  fonte, cor, fundo e cores condicionais (primeira regra que bate). Valores sem leitura mostram "—", nunca zero.
- Visualização escalável (a área lógica, ex. 1600×900, cabe em qualquer tela), tela cheia (Esc sai, setas
  trocam de dashboard) e rotação automática entre os dashboards marcados.
- Dashboards guardados no `config.db` (migração 4), com auditoria; imagens copiadas para a pasta de
  configuração com nome aleatório, só PNG/JPEG reconhecidos pelo conteúdo e até 5 MB.
- Lista de alarmes nos dashboards fica para a etapa 7 (módulo de alarmes).
- 49 testes novos (319 no total: 238 unitários e 81 de integração).

### Alterado
- Protocolo do pipe na versão 5 (`QueryHistory` e `ReadHistory`).
- Interface com TFM `net10.0-windows10.0.19041.0` (exigência do SkiaSharp.Views.WPF usado pelo ScottPlot).
- Infrastructure passa a referenciar a Application (implementa as portas de exportação).

## [0.5.0-etapa5] — 2026-12-22

### Adicionado
- Projeto `CodeControl.Historian`: histórico local em `history.db` (SQLite, WAL, `auto_vacuum` incremental,
  visão `HistoryView` legível), gravado por um `IAcquisitionSampleSink` com fila limitada que nunca trava a aquisição.
- Políticas de gravação por variável: periódica, por alteração, deadband, percentual, evento (operador + limite,
  sem código do usuário), gatilho por variável booleana e híbrida. A primeira leitura e toda mudança de qualidade
  sempre são gravadas.
- Retenção por variável (dias e máximo de registros) e limites globais (tamanho, registros, dias, espaço livre)
  com ação "excluir mais antigos", "arquivar e excluir" (copia, confere e só então exclui) ou "parar e alertar";
  limpeza em lotes, vacuum incremental e compactação programada.
- Bancos externos SQL Server (Microsoft.Data.SqlClient 8, MIT), MySQL/MariaDB (MySqlConnector 2.6, MIT) e
  PostgreSQL (Npgsql 10, licença PostgreSQL), com senha protegida por DPAPI e TLS opcional.
- Buffer offline em disco (`buffer.db`, store and forward): todo envio externo passa por ele; o registro só sai
  do buffer depois do commit no destino; inserção idempotente (sem duplicar na reconexão); recuperação com
  limite de registros/s; política de buffer cheio e alerta de capacidade.
- Tabelas personalizadas (uma coluna por variável, linhas alinhadas ao intervalo ou na borda de um gatilho,
  valor ausente como nulo ou último válido dentro da idade máxima, colunas `_Quality` opcionais).
- Prévia de estrutura com impressão digital: tabelas e colunas só são criadas depois de o operador ver os
  comandos; colunas existentes nunca são alteradas nem removidas; alterações ficam em `SchemaChanges`.
- Buffer offline também na republicação MQTT (opção por republicação).
- Tela **Banco de dados** (histórico local, limites, alertas, bancos externos com estado do buffer e tabelas
  personalizadas), editores de banco externo e de tabela, prévia de estrutura, visualizador de tabelas e seção
  **Armazenamento** no editor de variável.
- Pacote de instalação `CodeControl.DataHub-<versão>-win-x64.zip` gerado pelo CI (interface e serviço
  autocontidos, `Instalar.cmd`, `Desinstalar.cmd`, `LEIA-ME.txt`) e publicado como pré-lançamento da branch.
- Migração 3 do banco: `Variables.StorageSettings`, `MqttPublications.BufferOffline`, tabelas `ExternalDatabases`,
  `StorageTables` e `SchemaChanges`.
- 50 testes novos (278 no total), incluindo gravação real em PostgreSQL, MySQL, MariaDB e SQL Server no CI.

### Alterado
- Protocolo do pipe na versão 4 (comando `Storage`).
- A impressão digital do motor ignora campos só de armazenamento: mudar o histórico de uma variável não
  reinicia a leitura do equipamento.
- CI: o teste de fumaça do modo serviço roda sobre o pacote instalado por `scripts/install.ps1`; job Linux
  com SQL Server, MySQL, MariaDB e PostgreSQL em containers de serviço (só para teste).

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
