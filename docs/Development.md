# Guia de desenvolvimento

## Ambiente

- .NET SDK 10 (o `global.json` fixa a família 10.0 com `rollForward: latestFeature`).
- Windows para **executar** a interface. Em Linux/macOS é possível compilar tudo (graças a
  `EnableWindowsTargeting`) e rodar os testes, mas não abrir o WPF.
- IDE: Visual Studio 2026, Rider ou VS Code + C# Dev Kit.

```powershell
dotnet restore
dotnet build                                   # avisos são tratados como erro
dotnet test --solution CodeControl.DataHub.sln # Microsoft.Testing.Platform (xUnit v3)
dotnet run --project src/CodeControl.Desktop -- --data-dir .\dados-dev
```

Use `--data-dir` durante o desenvolvimento para não misturar seus testes com a pasta de dados
padrão (`C:\ProgramData\CodeControl\DataHub`).

## Regras de qualidade

- `TreatWarningsAsErrors` + `AnalysisLevel=latest-recommended` (em `Directory.Build.props`).
  Supressões ficam no `.editorconfig`, sempre com um comentário explicando o motivo.
- `Nullable` habilitado: o compilador avisa quando algo pode ser `null`.
  *(Equivalente ao `strictNullChecks` do TypeScript, mas valendo para toda a solução.)*
- Logs com `[LoggerMessage]` (gerado em tempo de compilação, sem alocação quando o nível está desligado).
- Nunca registrar senhas ou credenciais em log.
- Não ocultar exceções: registrar e mostrar ao usuário de forma compreensível.

## Convenções de código

- Um tipo público por arquivo, salvo tipos pequenos e muito relacionados (ex.: `records` de linha).
- Construtores primários (`class Foo(IBar bar)`) para injeção de dependência.
- Regras de negócio retornam `Result`/`Result<T>`; exceções só para falhas inesperadas.
- Serviços de aplicação verificam permissão (`IUserSession.Require(Permission.X)`) — a interface
  esconder um botão não é controle de acesso.
- Textos visíveis ao usuário em **português do Brasil**; nomes de código em inglês.
- Datas sempre em `DateTimeOffset` UTC no domínio e no banco; conversão para hora local só na tela.

### Como adicionar uma tela

1. Crie o ViewModel em `Desktop/ViewModels` herdando `DocumentViewModel` (chave, título, ícone).
   Sobrescreva `LoadAsync()` (carga inicial) e `Refresh()` (atualização periódica, sem I/O).
2. Crie a View em `Desktop/Views/Pages` (`UserControl`) usando os estilos de `Themes/Styles.xaml` e
   `Themes/Components.xaml`. Cores sempre por `DynamicResource Brush.*` (para o tema claro/escuro).
3. Registre o ViewModel no `App.BuildHost`, o `DataTemplate` em `MainWindow.xaml` e a chave em
   `ShellViewModel.CreateDocument` e `NavigationCatalog`.
4. Inclua a tela no roteiro do `SmokeTest` para ganhar captura e checagem de bindings no CI.
5. Tela que consulta o motor (ex.: MQTT) usa `Poller` em `Refresh()`: no máximo uma consulta assíncrona
   em andamento e um intervalo mínimo, sem travar o tick da interface.

### Como adicionar um diálogo de edição

Implemente `IEditorDialog` no ViewModel (título, ícone, erros, salvar/cancelar), crie o conteúdo como
`UserControl` em `Views/Dialogs/...`, registre o `DataTemplate` em `EditorDialogWindow.xaml` e abra com
`IDialogService.EditAsync<TViewModel>(vm => vm.InitializeAsync(...))`. A moldura (barra de título,
banner de erros e botões) é a mesma para todos.

### Como adicionar um protocolo

1. Implemente `IProtocolDriver` e `IProtocolDriverProvider` no projeto do protocolo.
2. Registre o provider no DI (`services.AddSingleton<IProtocolDriverProvider, MeuProvider>()`).
3. O formulário de dispositivo passa a oferecer o protocolo automaticamente (lista vem do registro).
4. Escreva testes de integração com um servidor/emulador local (sem depender de rede externa).

## Testes

| Projeto | O que cobre |
|---|---|
| `UnitTests` | validadores, escala, conversões, simulador, backoff, hash de senha; Modbus: endereços, ordem de bytes, CRC, quadros, agrupamento, escala inversa da escrita |
| `IntegrationTests` | SQLite real em pasta temporária: repositórios, migrações, autenticação/bloqueio, cadastro com permissões e auditoria, motor de aquisição (GOOD, BAD, STALE, reconexão), fluxo ponta a ponta com reinício |
| `IntegrationTests` (Modbus) | driver próprio contra o servidor FluentModbus: TCP real em 127.0.0.1 e RTU numa porta serial em memória (`MemorySerialLink`) |
| `UnitTests` (MQTT) | tópicos e curingas, `JsonPath` e descoberta de campos, decodificação de payload, formatos e tópicos da republicação, configuração do broker, proteção de segredos |
| `IntegrationTests` (MQTT) | broker MQTTnet real em porta livre de 127.0.0.1 com clientes TCP: autenticação, ACL, driver JSON, retidas, conexão externa compartilhada, escrita, explorer, republicação e loop |
| Teste de fumaça (`--smoke-test`) | a interface WPF real: abre todas as telas, tema claro, editores; falha em erro de binding |

Bibliotecas: **xunit.v3** e **Shouldly** (`valor.ShouldBe(esperado)`, mensagens de erro legíveis).

> **Comparação com TS:** `[Fact]` é o `it(...)` do Jest/Vitest; `Shouldly` faz o papel do
> `expect(...).toBe(...)`.

## Integração contínua

`.github/workflows/ci.yml` roda em `windows-latest` a cada push: restore, build Release, testes, o
teste de fumaça da interface com o motor integrado e, em seguida, a publicação e instalação do
serviço real com outro teste de fumaça conectado a ele (capturas em `smoke-output/servico`). As capturas de tela ficam no artefato `smoke-screenshots` e também no
branch `ci-screenshots` (substituído a cada execução) para visualização direta no GitHub.

### Testando com o serviço durante o desenvolvimento

Sem instalar nada, rode o serviço em modo console e a interface em outro terminal:

```powershell
dotnet run --project src/CodeControl.Service -- --data-dir .\dados-dev
dotnet run --project src/CodeControl.Desktop -- --data-dir .\dados-dev --runtime service
```

Use `--pipe-name` nos dois para não colidir com um serviço instalado. Os testes de integração do
pipe (`PipeTests`) sobem servidor e cliente no mesmo processo com um nome de pipe aleatório.

## Git

- Trabalhe em branches por etapa/tarefa (ex.: `etapa-2-servico`); `main` recebe via pull request.
- Mensagens de commit em português, no imperativo ("Adiciona…", "Corrige…").
- Atualize o `CHANGELOG.md` e o `PROJECT_CONTEXT.md` ao fim de cada etapa.

## Teste de carga e de longa duração (etapa 9)

`tools/CodeControl.LoadTest` sobe o motor real (aquisição + histórico local) com variáveis simuladas e mede
leituras/s, gravações, descartes, memória e CPU, gravando um CSV. Sai com código 1 se: alguma variável não
estiver GOOD no fim, as leituras ficarem abaixo de 80% do configurado, houver descarte, a gravação atrasar ou a
memória gerenciada (após coleta) crescer mais de 30% depois do aquecimento.

```powershell
# o mesmo que o CI roda (3 min)
dotnet run --project tools/CodeControl.LoadTest -c Release -- --variables 1000 --devices 10 --minutes 3
# longa duração: deixe rodando por horas e guarde o CSV
dotnet run --project tools/CodeControl.LoadTest -c Release -- --variables 2000 --minutes 720 --dir D:\carga --csv D:\carga\12h.csv
```

Resultado de referência (container Linux, 4 núcleos): 1.000 variáveis a cada 500 ms = 1.995 leituras/s,
1.000 registros/s no histórico, sem descarte, ~5 MB de memória gerenciada estável, CPU abaixo de 1%.
