# CodeControl DataHub

Concentrador de dados industriais para Windows: coleta variáveis de equipamentos (CLPs, inversores,
medidores, ESP32…), mostra os valores em tempo real e, nas próximas etapas, armazena histórico,
publica via MQTT e gera alarmes. Aplicativo **nativo** (C# / .NET 10 / WPF), que funciona **sem
internet, sem navegador e sem servidor externo**.

> **Estado atual: Etapa 4 (MQTT).** Protocolos disponíveis: **MQTT** (broker interno e brokers
> externos), **Modbus TCP**, **Modbus RTU** e o **Simulador** interno. Histórico, alarmes e relatórios
> chegam nas próximas etapas — veja o [ROADMAP](ROADMAP.md). As telas desses módulos aparecem no menu
> como "EM BREVE" e não simulam funcionamento.

## Instalar e usar (pacote pronto)

O CI gera, a cada push aprovado, o pacote `CodeControl.DataHub-<versão>-win-x64.zip` (interface e serviço
autocontidos: não exige .NET instalado). Ele fica nos **Releases** do repositório como pré-lançamento da
branch (`pacote-<branch>`) e também como artefato da execução do CI.

1. Extraia o ZIP inteiro e dê dois cliques em **Instalar.cmd** (pede permissão de administrador).
2. Abra o atalho **CodeControl DataHub** e crie o administrador no primeiro acesso.
3. Siga o `LEIA-ME.txt` do pacote: cadastro de um equipamento Modbus TCP, variáveis e histórico.

Atualizar = rodar o `Instalar.cmd` do pacote novo (com a interface fechada); os dados são mantidos.
**Desinstalar.cmd** remove serviço, programa e atalhos, e também preserva os dados.

## O que já funciona (Etapas 1 a 5)

| Recurso | Situação |
|---|---|
| Primeira execução: criação do administrador (sem senha padrão) | ✅ |
| Login com senha PBKDF2-SHA256 (600 mil iterações), bloqueio após 5 tentativas | ✅ |
| Histórico de acessos e auditoria de alterações | ✅ |
| Janela principal com menu lateral recolhível, abas, barra de status e painel de logs | ✅ |
| Tema escuro (padrão) e claro, layout salvo entre sessões | ✅ |
| Cadastro de dispositivos: criar, editar, duplicar, habilitar/desabilitar, excluir, testar conexão | ✅ |
| Cadastro de variáveis: criar, editar, duplicar, excluir, escala de engenharia, pré-visualização | ✅ |
| Simulador interno (aleatório, senoide, rampa, pulso, contador, constante, falhas simuladas) | ✅ |
| Motor de aquisição (um worker por dispositivo, fila limitada, reconexão com backoff) | ✅ |
| Monitoramento em tempo real com qualidade (GOOD, BAD, STALE, DISCONNECTED…) | ✅ |
| Painel inicial com indicadores e gráfico de tendência | ✅ |
| Diagnósticos (CPU, memória, fila, estado de cada dispositivo) | ✅ |
| Persistência em SQLite: fechar, reabrir e recuperar tudo | ✅ |
| Serviço do Windows com o motor de aquisição (coleta continua com a interface fechada) | ✅ etapa 2 |
| Interface ↔ serviço por Named Pipes, com reconexão automática e aviso de "serviço indisponível" | ✅ etapa 2 |
| Teste de conexão executado no motor (serviço), não na interface | ✅ etapa 2 |
| Sem serviço instalado, a interface roda o motor integrado (modo de desenvolvimento) | ✅ etapa 2 |
| Modbus TCP e RTU: holding/input registers, coils, discrete inputs, bits, textos | ✅ etapa 3 |
| Tipos de 16, 32 e 64 bits com ordem de bytes ABCD, CDAB, BADC e DCBA | ✅ etapa 3 |
| Agrupamento automático de leituras contíguas (com divisão em endereço inexistente) | ✅ etapa 3 |
| Vários escravos RTU na mesma porta serial, com fila única | ✅ etapa 3 |
| Escrita controlada (escrita liberada no cadastro, confirmação, permissão e auditoria) | ✅ etapa 3 |
| Diagnóstico de tráfego (requisições, timeouts, exceções, bytes; quadros em hexadecimal no log) | ✅ etapa 3 |
| Broker MQTT interno com autenticação obrigatória, permissões por tópico, TLS opcional e limites | ✅ etapa 4 |
| Tela do broker: endereço com copiar, clientes conectados (com desconexão), taxas, tópicos, erros | ✅ etapa 4 |
| Vários brokers externos, uma conexão compartilhada por broker, reconexão com backoff | ✅ etapa 4 |
| Variáveis MQTT com payload simples ou JSON (`$.energia.ativa`), horário de origem, STALE | ✅ etapa 4 |
| MQTT Explorer: árvore de tópicos, JSON formatado, histórico, publicação manual auditada | ✅ etapa 4 |
| Criar variáveis automaticamente a partir de uma mensagem JSON recebida | ✅ etapa 4 |
| Republicação (gateway) em JSON, valor, JSON agrupado ou template, com proteção contra loop | ✅ etapa 4 |
| Histórico local em SQLite com políticas periódica, alteração, deadband, %, evento, gatilho e híbrida | ✅ etapa 5 |
| Retenção por variável e limites globais (tamanho, registros, dias, disco) com arquivar/excluir/parar | ✅ etapa 5 |
| Bancos externos SQL Server, MySQL, MariaDB e PostgreSQL, com teste de conexão e TLS opcional | ✅ etapa 5 |
| Buffer offline em disco (store and forward) sem duplicar registros, também na republicação MQTT | ✅ etapa 5 |
| Tabelas personalizadas (uma coluna por variável) e prévia dos comandos antes de criar/alterar tabelas | ✅ etapa 5 |
| Tela Banco de dados e visualizador de tabelas (somente leitura) | ✅ etapa 5 |
| Pacote de instalação (ZIP com Instalar.cmd) testado no CI com o serviço instalado | ✅ etapa 5 |
| Históricos: gráfico com zoom, pan, cursor, eixo por unidade e legenda interativa; tabela e estatísticas | ✅ etapa 6 |
| Exportação CSV, XLSX, PNG e relatório PDF, com alinhamento por horário exato ou por intervalo | ✅ etapa 6 |
| Dashboards personalizados | ✅ etapa 6 |
| Alarmes: 11 tipos, histerese, atrasos, prioridades, reconhecimento e histórico de eventos | ✅ etapa 7 |
| Notificações por e-mail (SMTP/MailKit) com grupos, fila persistente, novas tentativas e e-mail de teste | ✅ etapa 7 |
| Usuários, grupos com permissões granulares, bloqueio por inatividade, acessos e auditoria | ✅ etapa 8 |
| Permissões conferidas também no serviço do Windows | ✅ etapa 8 |
| Variáveis calculadas por expressão (interpretador restrito, contador, horímetro, ciclos detectados) | ✅ etapa 8 |
| Relatórios programados em PDF, Excel ou CSV, com envio por e-mail (anexo) | ✅ etapa 8 |
| Licenciamento offline por máquina (FREE a ENTERPRISE, avaliação de 30 dias) | ✅ etapa 9 |
| Teste de carga e de longa duração (1.000 variáveis no CI) | ✅ etapa 9 |
| Rockwell EtherNet/IP (ControlLogix, CompactLogix, Micro800) | ✅ etapa 10 |
| API REST somente leitura com token | ✅ etapa 10 |
| Gateway Linux (systemd) | ✅ etapa 10 |
| Siemens S7 e OPC UA | avaliados, próxima etapa |

## Requisitos

- Windows 10 ou Windows 11, x64.
- [.NET SDK 10](https://dotnet.microsoft.com/download/dotnet/10.0) (para compilar).
  Para só executar uma versão publicada, basta o .NET Desktop Runtime 10.
- Opcional: Visual Studio 2026 / VS Code com C# Dev Kit / JetBrains Rider.

## Como compilar e executar

```powershell
git clone https://github.com/Ilgnerbecheleni/codecontrol-datahub.git
cd codecontrol-datahub
dotnet restore
dotnet build
dotnet test --solution CodeControl.DataHub.sln
dotnet run --project src/CodeControl.Desktop
```

Opções de linha de comando do aplicativo (`CodeControl.DataHub.exe`):

| Opção | Efeito |
|---|---|
| `--data-dir <pasta>` | Usa outra pasta de dados (útil para testes ou para vários projetos). |
| `--debug` | Grava logs em nível Debug. |
| `--runtime auto\|service\|embedded` | Onde roda o motor. `auto` (padrão): usa o serviço se ele responder; senão, o motor integrado. `service`: sempre o serviço (fica reconectando se ele estiver parado). `embedded`: sempre integrado. |
| `--pipe-name <nome>` | Nome do Named Pipe (padrão `CodeControl.DataHub.Runtime`; também `CODECONTROL_DATAHUB_PIPE`). |
| `--smoke-test <pasta>` | Teste automatizado da interface com dados temporários; gera capturas PNG e `report.txt`. Com `--data-dir` e `--require-service`, valida a conversa com o serviço instalado. Com `--modbus-test 127.0.0.1:1502`, também lê e escreve no servidor Modbus de teste. |

A variável de ambiente `CODECONTROL_DATAHUB_HOME` tem o mesmo efeito de `--data-dir`.

## Serviço do Windows (etapa 2)

O motor de aquisição pode rodar como serviço do Windows, para a coleta continuar com a interface
fechada ou sem ninguém logado. Em um PowerShell **como Administrador**:

```powershell
dotnet publish src/CodeControl.Service -c Release -r win-x64 --self-contained false -o C:\CodeControl\service
.\scripts\install-service.ps1 -ExePath C:\CodeControl\service\CodeControl.DataHub.Service.exe
# opcional: -DataDir D:\Dados\DataHub  -PipeName OutroNome
```

O script cria a pasta de dados (padrão `C:\ProgramData\CodeControl\DataHub`), dá permissão de
modificação ao grupo **Usuários** (a interface e o serviço usam o mesmo `config.db`), registra o
serviço `CodeControlDataHub` com início automático e reinício em caso de falha, e o inicia.
Para remover: `.\scripts\uninstall-service.ps1` (os dados são preservados).

Com o serviço em execução, basta abrir a interface: ela encontra o serviço, usa a pasta de dados
dele e mostra **"Serviço do Windows"** na barra de status. Iniciar/pausar/parar a aquisição vale para
o serviço, que lembra o último estado ao reiniciar. Se o serviço parar, a barra de status mostra
um alerta vermelho, as variáveis ficam **DISCONNECTED** e a interface reconecta sozinha quando ele
voltar. Em **Diagnósticos**, o cartão "Comunicação com o motor" mostra endereço, processo, tempo de
ida e volta, reconexões e o último erro.

## Testar Modbus sem equipamento (etapa 3)

```powershell
dotnet run --project tools/CodeControl.ModbusTestServer -- --port 1502
```

Em outro terminal, abra o DataHub e cadastre um dispositivo **Modbus TCP** com IP `127.0.0.1`, porta
`1502` e Unit ID `1`. Crie variáveis com os endereços abaixo e inicie a aquisição:

| Variável | Endereço | Tipo | Observação |
|---|---|---|---|
| Temperatura | `HR:0` | Int16 | Escala fator 0,1 → 75 a 85 °C |
| Pressão | `40002` | Float32 | Numeração Modicon (= `HR:1`) |
| Vazão | `HR:3@CDAB` | Float32 | Palavras invertidas |
| Identificação | `HR:20#5` | Texto | Mostra `TESTE-01` |
| Setpoint | `HR:100` | Float32 | Marque "Permitir escrita" e use **Monitoramento → Escrever valor** |
| Bomba / Alarme | `CO:0` / `DI:0` | Booleano | Alternam sozinhos |

Detalhes de endereços, ordem de bytes, agrupamento, RTU e escrita: [docs/Protocols.md](docs/Protocols.md).

## Testar MQTT sem equipamento (etapa 4)

1. **Broker MQTT**: crie um usuário (ex.: `sensor`, senha com 8+ caracteres), marque **Broker
   habilitado** e salve. O endereço aparece no topo (`mqtt://127.0.0.1:1883`) com botão de copiar.
2. Publique de qualquer cliente MQTT (ou pelo próprio **MQTT Explorer → Publicar mensagem**) no
   tópico `fabrica/linha1/sensor1` o payload
   `{"temperatura": 23.5, "energia": {"ativa": 1520.4}, "ts": "2026-12-21T12:00:00Z"}`.
3. No **MQTT Explorer**, selecione o tópico e clique em **Criar variáveis**: marque os campos, ajuste
   nomes/tipos e confirme. As variáveis aparecem em Variáveis e Monitoramento (somente leitura).
4. Em **Comunicação**, cadastre uma republicação: escolha variáveis do simulador ou do Modbus, o
   broker de destino e o formato; os tópicos `datahub/...` aparecem no explorer.

Para outro computador conectar, escolha o IP da rede em "Endereço de escuta" (há confirmação) e libere
a porta no firewall. Detalhes: [docs/Protocols.md](docs/Protocols.md#mqtt-etapa-4).

## Roteiro de teste manual (primeira entrega)

1. Abra o aplicativo. Na primeira execução aparece **"Bem-vindo ao CodeControl DataHub"**: informe
   usuário, nome e senha (mínimo 8 caracteres, com letras e números) e confirme.
2. Você entra direto na **Visão geral**. Clique em **Cadastrar dispositivo simulado**.
3. Dê um nome (ex.: `ESP32 Reservatório`), um grupo (ex.: `Utilidades`) e salve.
4. Em **Dispositivos**, selecione o dispositivo e clique em **Nova variável**. Crie, por exemplo:
   `Nível` (Float32, `%`, sinal Senoide 0–100) e `Vazão` (Float32, `m³/h`, sinal Aleatório 10–25).
5. Edite uma variável (duplo clique na linha), mude a unidade e salve. Exclua outra e confirme.
6. Clique em **Iniciar aquisição** na barra superior (ou `F5`).
7. Abra **Monitoramento**: os valores mudam em tempo real com qualidade **GOOD**.
   Teste os filtros por dispositivo, qualidade e a busca.
8. Em **Diagnósticos**, veja leituras/s, fila interna e o estado de cada dispositivo.
9. Feche o aplicativo (no modo integrado ele avisa que a aquisição vai parar) e abra de novo: faça
   login e confira que dispositivos, variáveis, abas abertas e tema foram recuperados.
10. Com o serviço instalado: feche a interface, espere um pouco e abra de novo. Em **Diagnósticos**,
    os totais de leituras continuaram crescendo enquanto a janela estava fechada. Pare o serviço
    (`Stop-Service CodeControlDataHub`): o alerta aparece e as variáveis ficam DISCONNECTED; inicie-o
    de novo e a interface reconecta sozinha.

Atalhos: `Ctrl+N` novo dispositivo · `Ctrl+B` menu lateral · `Ctrl+L` logs · `Ctrl+S` salvar área de
trabalho · `F5` iniciar · `Shift+F5` parar · `Ctrl+Shift+T` alternar tema.

## Onde ficam os dados

Por padrão em `C:\ProgramData\CodeControl\DataHub` (se não houver permissão, em
`%LOCALAPPDATA%\CodeControl\DataHub`):

```
config\config.db     cadastro, usuários, auditoria (SQLite, modo WAL)
logs\                logs diários (rotação por tamanho, 30 arquivos)
history\history.db   histórico local (tabela History, visão HistoryView, tabelas personalizadas)
history\archive\     arquivos de registros antigos (ação "arquivar e excluir")
buffer\buffer.db     buffer offline dos bancos externos e da republicação MQTT
backups\             reservado para backups do banco
```

O layout da interface (abas, tema, tamanho da janela) é preferência do usuário do Windows e fica em
`%LOCALAPPDATA%\CodeControl\DataHub\layout.json`. **Nenhum banco existente é apagado** pelo aplicativo;
as migrações só criam estruturas novas.

## Estrutura da solução

```
CodeControl.DataHub.sln
src/
  CodeControl.Core              Domínio: entidades, validação, regras (sem dependências)
  CodeControl.Contracts         Contratos entre interface e motor (IRuntimeClient, snapshots)
  CodeControl.Application       Casos de uso: autenticação, cadastro, permissões, auditoria
  CodeControl.Storage           SQLite + Dapper: repositórios e migrações
  CodeControl.Infrastructure    Senhas (PBKDF2), caminhos, logs (Serilog)
  CodeControl.Runtime           Motor de aquisição, drivers e simulador
  CodeControl.Desktop           Interface WPF (MVVM) — gera CodeControl.DataHub.exe
  CodeControl.Service           Serviço do Windows (motor + Named Pipes)
  CodeControl.Protocols.Modbus  Drivers Modbus TCP e RTU
  CodeControl.Protocols.Mqtt    Broker interno, brokers externos, driver, explorer, republicação
  CodeControl.Alarms            (etapa 7)   CodeControl.Reporting      (etapa 8)
tests/
  CodeControl.UnitTests         regras de domínio, escala, simulador, backoff, senhas
  CodeControl.IntegrationTests  SQLite real, serviços, aquisição e fluxo ponta a ponta
tools/
  CodeControl.ModbusTestServer  escravo Modbus TCP de teste (desenvolvimento, não vai no produto)
docs/                           arquitetura, banco, protocolos, roadmap, desenvolvimento
```

Leia [docs/Architecture.md](docs/Architecture.md) para entender as camadas e as decisões, e
[docs/Development.md](docs/Development.md) para convenções e como contribuir.

## Bibliotecas utilizadas

Todas gratuitas, mantidas e com licença compatível com uso comercial:

| Biblioteca | Uso | Licença |
|---|---|---|
| CommunityToolkit.Mvvm 8.4 | MVVM (ObservableProperty, RelayCommand) | MIT |
| Microsoft.Data.Sqlite 10 | Driver SQLite | MIT |
| Dapper 2.1 | Micro-ORM | Apache 2.0 |
| Microsoft.Extensions.Hosting / DI / Logging 10 | Host, injeção de dependência | MIT |
| Serilog 4 + Sinks.File + Extensions.Hosting | Logs estruturados em arquivo | Apache 2.0 |
| System.IO.Ports 10 | Porta serial (Modbus RTU) | MIT |
| xunit.v3 + Shouldly (só testes) | Testes | Apache 2.0 / BSD-3 |
| FluentModbus 5.3 (só testes e `tools/`) | Servidor Modbus independente para validar o driver | MIT |
| MQTTnet 5.2 + MQTTnet.Server 5.2 | Cliente e broker MQTT | MIT |
| System.Security.Cryptography.ProtectedData 10 | DPAPI para senhas de brokers externos | MIT |

Sem Electron, WebView, Docker, Python ou componentes pagos.

## Licença

Software proprietário da CodeControl. Todos os direitos reservados.
