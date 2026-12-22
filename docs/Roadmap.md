# Roadmap detalhado

Cada etapa termina com o projeto **compilando, testado e utilizável**. Nada é marcado como pronto
sem evidência (teste automatizado, teste de fumaça da interface ou roteiro manual documentado).

## Etapa 1 — Fundação, interface e simulador ✅

Entregue:
- Solução em camadas (Core, Contracts, Application, Storage, Infrastructure, Runtime, Desktop, Service)
  e projetos reservados para Modbus, MQTT, Alarmes e Relatórios.
- Banco de configurações SQLite com migrações versionadas (WAL).
- Primeira execução com criação do administrador, login PBKDF2, bloqueio, histórico de acesso e auditoria.
- Interface WPF MVVM: menu lateral recolhível, abas, barra de status, painel de logs, tema escuro/claro,
  layout salvo.
- CRUD completo de dispositivos e variáveis com validação, duplicação, escala e pré-visualização.
- Simulador interno com seis sinais e falhas configuráveis.
- Motor de aquisição com worker por dispositivo, fila limitada, backoff, qualidade e STALE.
- Monitoramento em tempo real, painel com indicadores e tendência, diagnósticos.
- 66 testes (unidade + integração) e teste de fumaça da interface no Windows (CI).

Limitações da etapa 1 resolvidas na etapa 2: motor preso ao processo da interface e serviço sem
canal com a interface. Continua: apenas o usuário administrador (cadastro de usuários na etapa 8).

## Etapa 2 — Serviço do Windows e Named Pipes ✅

Entregue:
- Motor de aquisição hospedado no `CodeControl.DataHub.Service`, instalável com
  `scripts/install-service.ps1` (início automático, reinício em falha) e removível sem apagar dados.
- Protocolo versionado sobre **Named Pipes** (JSON com prefixo de tamanho, limite de 16 MB) com ACL
  local (SYSTEM, Administradores, Usuários autenticados; acesso pela rede negado).
- `PipeRuntimeClient`: cache local por polling (500 ms), reconexão com backoff (0,5 s → 5 s),
  variáveis DISCONNECTED e alerta na barra de status enquanto o serviço está fora.
- Estado desejado (executando/pausado/parado) persistido pelo serviço e restaurado ao reiniciar.
- Teste de conexão executado no motor; logs do serviço no painel da interface ("Serviço · …").
- Modo automático na interface (serviço ou motor integrado) e cartão de comunicação em Diagnósticos.
- 9 testes de pipe (75 no total) e CI que instala o serviço real e roda a interface contra ele.

Limitações conhecidas:
- Qualquer usuário autenticado da máquina pode enviar comandos ao serviço; o usuário da interface
  é registrado só para auditoria. Autorização por perfil chega na etapa 8.
- A interface ainda lê/grava o cadastro direto no `config.db` compartilhado (o serviço só é avisado
  para recarregar). Centralizar a escrita no serviço fica para quando houver acesso remoto.
- Atualização por polling (500 ms), não por push; suficiente para a tela, revisar na etapa 6.

## Etapa 3 — Modbus TCP e RTU ✅

Entregue:
- Implementação própria do protocolo (funções 01–06, 15, 16), TCP (MBAP) e RTU (CRC-16).
- Endereços por área (`HR:100`) ou Modicon (`40101`), bits, textos e ordem de bytes por dispositivo/variável.
- Agrupamento de leituras contíguas com divisão automática quando o equipamento recusa um bloco.
- Portas seriais compartilhadas com fila única; configuração divergente na mesma porta é recusada.
- Timeout por requisição; exceção do equipamento = BAD só na variável; timeout/E-S = reconexão.
- Escrita controlada (variável liberada, permissão, confirmação, auditoria), também pelo pipe (protocolo v2).
- Diagnóstico de tráfego por dispositivo e log de quadros em hexadecimal.
- Servidor Modbus de teste em `tools/`; CI lê e escreve nele pela interface e pelo serviço.
- 137 testes (62 novos), com o driver validado contra um servidor Modbus independente (FluentModbus).

Limitações conhecidas:
- RTU validado com porta serial em memória (quadros e CRC reais); sem teste automatizado em hardware RS-485.
- Sem Modbus RTU sobre TCP (encapsulado) nem ASCII; sem as funções 20–24 (arquivos, FIFO, máscara).
- Escrita em bit de registrador não é suportada (exigiria ler-modificar-gravar sem atomicidade).
- Sem tela dedicada de tráfego em tempo real: contadores em Diagnósticos e quadros no log Debug.

## Etapa 4 — MQTT ✅

Entregue:
- Broker interno (MQTTnet.Server): desligado e restrito a 127.0.0.1 por padrão, autenticação
  obrigatória, usuários com hash PBKDF2 e permissões por tópico, TLS opcional, limites, retenção.
- Tela Broker MQTT (estado, endereço com copiar, interfaces, clientes com desconexão, taxas, erros).
- Conexões com brokers externos compartilhadas, reconexão com backoff e jitter, senhas protegidas (DPAPI).
- Driver MQTT orientado a eventos: payload simples ou JSON por caminho, várias variáveis por tópico
  com parse único, timestamp de origem, descarte de mensagens antigas, STALE por variável.
- Escrita por publicação (permissão, confirmação, auditoria, sem reenvio).
- MQTT Explorer com criação automática de variáveis a partir de uma mensagem JSON.
- Republicação (gateway) com 4 formatos, 3 modos e proteção contra loop (cadastro + contador de saltos).
- Pipe na versão 3. 228 testes (91 novos).

Limitações conhecidas:
- Sessões persistentes e mensagens retidas do broker ficam só em memória (perdidas ao reiniciar o serviço).
- ~~Republicação sem buffer offline~~ resolvido na etapa 5 (opção "buffer offline" por republicação).
- TLS do broker e das conexões não foi testado com certificado real no CI (só a configuração).
- Contador de saltos só em MQTT 5 (3.1.1 não tem propriedades de usuário).
- DPAPI no escopo da máquina: qualquer processo local com acesso ao `config.db` consegue decifrar.
- Sem MQTT sobre WebSocket e sem bridge broker-a-broker; integração SaaS só preparada (formatos e tópicos).

## Etapa 5 — Histórico e bancos externos ✅ (atual)

Entregue:
- Histórico local (`history.db`) com 7 políticas de gravação, retenção por variável e limites globais
  (excluir, arquivar e excluir, parar e alertar), limpeza em lotes e compactação programada.
- Bancos externos SQL Server, MySQL, MariaDB e PostgreSQL (testados no CI com servidores reais).
- Buffer offline em disco para bancos externos e republicação MQTT, sem perda silenciosa e sem duplicar.
- Tabelas personalizadas (uma coluna por variável) e prévia obrigatória dos comandos de estrutura.
- Tela Banco de dados, editores, prévia de estrutura, visualizador de tabelas e seção Armazenamento na variável.
- Pacote de instalação ZIP (`Instalar.cmd`) testado no CI com o serviço instalado a partir dele.
- Pipe na versão 4. 278 testes (50 novos).

Limitações conhecidas / pendências:
- Backups automáticos do cadastro (seção 6) ficaram para a próxima entrega.
- Alerta ao administrador só registrado na tela e no log; envio por e-mail chega com as notificações (etapa 7).
- O histórico de horas de dados por variável depende do disco local; não há réplica do `history.db`.
- Trocar a pasta do histórico vale ao reiniciar o motor, e os arquivos antigos não são movidos.
- Consulta do histórico com gráfico e exportação é da etapa 6 (hoje: visualizador das últimas 200 linhas).

## Etapa 6 — Consultas, gráficos e dashboards

Entregue (0.6.0-etapa6):
- Tela Históricos: filtros, períodos rápidos e personalizado, agregação, gráfico (linha, área, barras, degrau)
  com zoom, pan, cursor, eixo por unidade e legenda interativa; tabela e estatísticas.
- Exportação CSV, XLSX, PNG e PDF com alinhamento exato ou por intervalo. Pipe na versão 5.
- Editor de dashboards com 14 componentes, propriedades, cores condicionais, tela cheia e rotação. 319 testes.

Pendente:
- Consulta do histórico gravado em bancos externos (hoje só o histórico local).
- Cursor duplo (diferença entre dois instantes) e anotações no gráfico.

## Etapa 7 — Alarmes e notificações

Entregue (0.7.0-etapa7):
- Módulo de alarmes no motor com 11 tipos, histerese, atrasos, prioridades e reconhecimento. Pipe na versão 6.
- Histórico de eventos (events.db), alarmes ativos persistidos, telas Alarmes e Notificações.
- E-mail por MailKit com fila persistente, novas tentativas, limite por hora e repetição. 352 testes.

Pendente:
- Alarmes de sistema valem para "qualquer" banco ou conexão MQTT (escolher um alvo específico pela tela).
- Outros canais (Telegram, webhooks, Teams): a interface `INotificationChannel` já os comporta.
- Componente "lista de alarmes" nos dashboards.

## Etapa 8 — Recursos avançados

Entregue (0.8.0-etapa8):
- Usuários e grupos com 15 permissões granulares, conferidas na interface e no serviço.
- Troca obrigatória de senha, redefinição, desbloqueio, bloqueio por inatividade, acessos e auditoria.
- Variáveis calculadas com interpretador restrito, ordem de dependência, ciclos e qualidade.
- Relatórios programados (PDF, Excel, CSV) no motor, com retomada de gerações perdidas, guarda por prazo e
  e-mail com anexo. 410 testes.

Pendente:
- Relatório com gráfico no PDF (hoje só tabelas) e modelos de relatório personalizados.
- Lista de alarmes como componente de dashboard.
- O serviço confere permissões pelo nome do usuário informado pela interface (o pipe só aceita usuários
  autenticados do Windows da máquina); não há sessão assinada entre interface e serviço.

## Etapa 9 — Comercialização

Entregue (0.9.0-etapa9):
- Licença por máquina, ativação offline assinada (só a chave pública no executável), edições FREE a
  ENTERPRISE, avaliação de 30 dias, modo de desenvolvimento, validação no serviço, ferramenta de emissão.
- Teste de carga/longa duração (`tools/CodeControl.LoadTest`) no CI; corrigida a cadência de leitura.
- Atualização pelo pacote com cópia do cadastro antes.

Pendente:
- Ativação online e servidor de licenças; instalador MSI/assinatura digital (etapa 10).

## Etapa 10 — Expansão industrial

Entregue (0.10.0-etapa10):
- Rockwell EtherNet/IP (ControlLogix, CompactLogix, Micro800) com libplctag.
- API REST somente leitura com token.
- Gateway Linux (systemd) com pacote próprio.

Pendente:
- Siemens S7 (S7netplus) e OPC UA cliente/servidor (UA-.NETStandard): bibliotecas avaliadas (MIT); adiados
  pelo usuário em 22/12/2026.
- Integração com o SaaS CodeControl (depende da API do SaaS).
- Gateway: cofre de credenciais próprio no Linux (hoje as senhas protegidas por DPAPI no Windows não são
  lidas lá); edição do cadastro sem a interface do Windows.
- Leitura de matrizes inteiras e de UDT completo numa variável; navegador de tags do CLP.
- API: escrita com escopos por token, HTTPS embutido.
- Instalador MSI/MSIX e assinatura de código; ativação online de licença.
