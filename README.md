# CodeControl DataHub

Concentrador de dados industriais para Windows: coleta variáveis de equipamentos (CLPs, inversores,
medidores, ESP32…), mostra os valores em tempo real e, nas próximas etapas, armazena histórico,
publica via MQTT e gera alarmes. Aplicativo **nativo** (C# / .NET 10 / WPF), que funciona **sem
internet, sem navegador e sem servidor externo**.

> **Estado atual: Etapa 1 (fundação).** O único protocolo disponível é o **Simulador** interno.
> Modbus TCP/RTU, MQTT, histórico, alarmes e relatórios chegam nas próximas etapas — veja o
> [ROADMAP](ROADMAP.md). As telas desses módulos aparecem no menu como "EM BREVE" e não simulam
> funcionamento.

## O que já funciona (Etapa 1)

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
| Serviço do Windows | ⚠️ projeto mínimo; a interface ainda roda o motor no próprio processo (etapa 2) |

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
| `--smoke-test <pasta>` | Teste automatizado da interface com dados temporários; gera capturas PNG e `report.txt`. |

A variável de ambiente `CODECONTROL_DATAHUB_HOME` tem o mesmo efeito de `--data-dir`.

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
9. Feche o aplicativo (ele avisa que a aquisição vai parar) e abra de novo: faça login e confira
   que dispositivos, variáveis, abas abertas e tema foram recuperados.

Atalhos: `Ctrl+N` novo dispositivo · `Ctrl+B` menu lateral · `Ctrl+L` logs · `Ctrl+S` salvar área de
trabalho · `F5` iniciar · `Shift+F5` parar · `Ctrl+Shift+T` alternar tema.

## Onde ficam os dados

Por padrão em `C:\ProgramData\CodeControl\DataHub` (se não houver permissão, em
`%LOCALAPPDATA%\CodeControl\DataHub`):

```
config\config.db     cadastro, usuários, auditoria (SQLite, modo WAL)
logs\                logs diários (rotação por tamanho, 30 arquivos)
history\  buffer\    reservados para as etapas 5 (histórico) e 4/5 (store and forward)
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
  CodeControl.Service           Serviço do Windows (mínimo nesta etapa)
  CodeControl.Protocols.Modbus  (etapa 3)   CodeControl.Protocols.Mqtt (etapa 4)
  CodeControl.Alarms            (etapa 7)   CodeControl.Reporting      (etapa 6)
tests/
  CodeControl.UnitTests         regras de domínio, escala, simulador, backoff, senhas
  CodeControl.IntegrationTests  SQLite real, serviços, aquisição e fluxo ponta a ponta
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
| xunit.v3 + Shouldly (só testes) | Testes | Apache 2.0 / BSD-3 |

Sem Electron, WebView, Docker, Python ou componentes pagos.

## Licença

Software proprietário da CodeControl. Todos os direitos reservados.
