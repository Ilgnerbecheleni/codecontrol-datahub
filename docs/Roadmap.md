# Roadmap detalhado

Cada etapa termina com o projeto **compilando, testado e utilizável**. Nada é marcado como pronto
sem evidência (teste automatizado, teste de fumaça da interface ou roteiro manual documentado).

## Etapa 1 — Fundação, interface e simulador ✅ (atual)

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

Limitações conhecidas:
- O motor roda no processo da interface (fechar o app para a coleta).
- O projeto `Service` só hospeda o motor; ainda não há comunicação interface ↔ serviço.
- Apenas o usuário administrador (cadastro de usuários na etapa 8).

## Etapa 2 — Serviço do Windows e Named Pipes

- Motor de aquisição hospedado no `CodeControl.DataHub.Service` (instalável como serviço).
- `IRuntimeClient` remoto via **Named Pipes** com ACL restrita a usuários locais autorizados.
- Interface detecta serviço ausente/parado e orienta o usuário; reconexão automática.
- Coleta continua com a interface fechada.

## Etapa 3 — Modbus TCP e RTU

- Drivers Modbus TCP e RTU, agrupamento de leituras, ordem de bytes/palavras.
- Portas seriais compartilhadas com fila única por porta.
- Escrita controlada (só variáveis com escrita liberada, com confirmação e auditoria).
- Diagnóstico de tráfego.

## Etapa 4 — MQTT

- Cliente MQTT (publicação de variáveis e leitura por tópico/JSON).
- Broker integrado com autenticação obrigatória.
- MQTT Explorer embutido.

## Etapa 5 — Histórico e bancos externos

- Histórico local em SQLite com retenção configurável.
- Gravação em SQL Server, MySQL/MariaDB e PostgreSQL.
- Buffer offline (*store and forward*) e backups automáticos do cadastro.

## Etapa 6 — Consultas, gráficos e dashboards

- Consulta histórica com gráficos (zoom, cursores, estatísticas).
- Exportação CSV, XLSX, PNG e PDF (bibliotecas com licença compatível).
- Editor de dashboards com indicadores, gauges, tanques e modo tela cheia.

## Etapa 7 — Alarmes e notificações

- Alarmes por variável com histerese, atrasos, prioridades e reconhecimento.
- Histórico de eventos e notificações por e-mail (SMTP).

## Etapa 8 — Usuários, permissões e relatórios

- Cadastro de usuários e grupos, permissões granulares, bloqueio por inatividade.
- Relatórios e exportações programadas.

## Etapa 9 — Licenciamento

- Licença por máquina, ativação offline assinada (chave pública no executável, nunca a privada).
- Edições FREE, STARTER, PROFESSIONAL e ENTERPRISE.

## Etapa 10 — Instalador e empacotamento

- Instalador (MSIX ou WiX), assinatura de código, atualização, exportação/importação de projeto
  (sem senhas por padrão).
