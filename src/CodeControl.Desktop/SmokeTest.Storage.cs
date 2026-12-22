using System.Windows;
using CodeControl.Application.Storage;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Core.Storage;
using CodeControl.Core.Variables;
using CodeControl.Desktop.ViewModels;
using CodeControl.Desktop.ViewModels.Storage;
using CodeControl.Desktop.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;

namespace CodeControl.Desktop;

/// <summary>
/// Etapa 5 no teste de fumaça: histórico local (política periódica e por alteração), tabela personalizada criada só
/// depois da prévia aprovada e, quando o CI fornece um PostgreSQL (variável CODECONTROL_SMOKE_POSTGRES), envio a um
/// banco externo pelo buffer offline. Tudo pelo mesmo <see cref="IStorageRuntime"/> da interface (no CI de serviço, via pipe).
/// </summary>
internal sealed partial class SmokeTest
{
    private const string CustomTableName = "Linha1_Processo";
    private const string PreviewTableName = "Linha1_Energia";

    private Guid? _externalDatabaseId;
    private Guid? _customTableId;

    private async Task SetupStorageAsync(IServiceProvider services)
    {
        var config = services.GetRequiredService<StorageConfigurationService>();
        var variableService = services.GetRequiredService<VariableService>();

        if (Environment.GetEnvironmentVariable("CODECONTROL_SMOKE_POSTGRES") is { Length: > 0 } pg)
        {
            var parts = pg.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Split('=', 2))
                .Where(p => p.Length == 2)
                .ToDictionary(p => p[0].Trim().ToLowerInvariant(), p => p[1].Trim());
            var created = await config.SaveDatabaseAsync(
                new ExternalDatabase
                {
                    Name = "PostgreSQL do CI",
                    Kind = ExternalDatabaseKind.PostgreSql,
                    Host = parts.GetValueOrDefault("host", "127.0.0.1"),
                    Port = int.Parse(parts.GetValueOrDefault("port", "5432"), System.Globalization.CultureInfo.InvariantCulture),
                    Database = parts.GetValueOrDefault("database", "datahub"),
                    UserName = parts.GetValueOrDefault("user", "postgres"),
                    WriteIntervalMs = 1000,
                    Enabled = true,
                },
                Application.Mqtt.SecretUpdate.Set(parts.GetValueOrDefault("password", string.Empty)));
            Check(created.IsSuccess, "Cadastrar o PostgreSQL do CI: " + created.ErrorMessage);
            _externalDatabaseId = created.IsSuccess ? created.Value.Id : null;
        }

        var targets = new StorageTargetSet(true, _externalDatabaseId is { } id ? [id] : []).Format();
        var all = await variableService.ListAsync();
        var periodic = all.Where(v => v.Name is "Temperatura do forno" or "Velocidade da esteira" or "Peças produzidas" || v.Name.EndsWith("(Modbus)", StringComparison.Ordinal) || v.Name == "Vazão (Modbus, CDAB)").ToList();
        foreach (var variable in periodic)
        {
            variable.StoreHistory = true;
            variable.StorageIntervalMs = 1000;
            variable.StorageTargets = targets;
            variable.StorageSettingsJson = new VariableStorageSettings { Policy = StoragePolicy.Periodic, RetentionDays = 30 }.Write();
            var saved = await variableService.UpdateAsync(variable);
            Check(saved.IsSuccess, $"Ligar histórico em {variable.Name}: {saved.ErrorMessage}");
        }

        if (all.FirstOrDefault(v => v.Name == "Bomba ligada") is { } pump)
        {
            pump.StoreHistory = true;
            pump.StorageTargets = targets;
            pump.StorageSettingsJson = new VariableStorageSettings { Policy = StoragePolicy.OnChange }.Write();
            var saved = await variableService.UpdateAsync(pump);
            Check(saved.IsSuccess, "Ligar histórico por alteração na bomba: " + saved.ErrorMessage);
        }

        var columns = all.Where(v => v.Name is "Temperatura do forno" or "Velocidade da esteira" or "Peças produzidas" or "Temperatura (Modbus)" or "Pressão (Modbus)")
            .Select(v => new StorageTableColumn(v.Id, SqlIdentifier.Suggest(v.Name)))
            .ToList();
        var table = await config.SaveTableAsync(new StorageTable
        {
            Name = "Linha 1 - Processo",
            TableName = CustomTableName,
            IntervalMs = 1000,
            MissingValuePolicy = MissingValuePolicy.Null,
            IncludeQualityColumns = true,
            Columns = columns,
            Enabled = true,
        });
        Check(table.IsSuccess, "Criar tabela personalizada: " + table.ErrorMessage);
        _customTableId = table.IsSuccess ? table.Value.Id : null;
        Log($"Armazenamento: histórico ligado em {periodic.Count + 1} variável(is), tabela {CustomTableName} com {columns.Count} coluna(s){(_externalDatabaseId is null ? string.Empty : ", destino PostgreSQL")}.");
    }

    private async Task CheckStorageAsync(IServiceProvider services)
    {
        var storage = services.GetRequiredService<IStorageRuntime>();

        // Nada é criado sem prévia: a tabela personalizada só existe depois de aplicar o plano aprovado.
        var plan = await storage.InspectStructureAsync(null);
        Check(plan.Error is null, "Prévia da estrutura local: " + plan.Error);
        Check(plan.Items.Any(i => i.Table == CustomTableName && i.Action == StructureAction.Create), $"A prévia local deveria propor criar {CustomTableName}.");
        var applied = await storage.ApplyStructureAsync(null, plan.Fingerprint, "admin");
        Check(applied.Success, "Aplicar estrutura local: " + applied.Message);
        var again = await storage.InspectStructureAsync(null);
        Check(!again.HasChanges, "Depois de aplicar, a estrutura local deveria estar em dia.");
        var stale = await storage.ApplyStructureAsync(null, plan.Fingerprint, "admin");
        Check(!stale.Success, "Uma prévia antiga não pode ser aplicada depois que a estrutura mudou.");

        var recorded = await WaitStatusAsync(storage, s => s.Local.Records >= 10, TimeSpan.FromSeconds(30));
        Check(recorded?.Local.Records >= 10, $"O histórico local deveria ter registros (tem {recorded?.Local.Records ?? 0}).");

        var history = await storage.PreviewTableAsync(null, "HistoryView", 20);
        Check(history.Error is null && history.Rows.Count > 0, "A visão HistoryView deveria ter linhas: " + history.Error);

        var rowsOk = false;
        TablePreview? custom = null;
        for (var i = 0; i < 30 && !rowsOk; i++)
        {
            custom = await storage.PreviewTableAsync(null, CustomTableName, 20);
            rowsOk = custom.Error is null && custom.Rows.Count >= 2;
            if (!rowsOk)
            {
                await Task.Delay(500);
            }
        }

        Check(rowsOk, $"A tabela personalizada {CustomTableName} deveria receber linhas: {custom?.Error}");
        Check(custom?.Columns.Contains("DateTimeUTC") == true, "A tabela personalizada deveria ter a coluna DateTimeUTC.");

        if (_externalDatabaseId is { } dbId)
        {
            var test = await storage.TestDatabaseAsync(dbId);
            Check(test.Success, "Teste do PostgreSQL: " + test.Message);
            var pgPlan = await storage.InspectStructureAsync(dbId);
            Check(pgPlan.Error is null, "Prévia da estrutura no PostgreSQL: " + pgPlan.Error);
            if (pgPlan.HasChanges)
            {
                var pgApplied = await storage.ApplyStructureAsync(dbId, pgPlan.Fingerprint, "admin");
                Check(pgApplied.Success, "Criar estrutura no PostgreSQL: " + pgApplied.Message);
            }

            var sent = await WaitStatusAsync(storage, s => s.Destinations.Any(d => d.DatabaseId == dbId && d.Sent > 0), TimeSpan.FromSeconds(40));
            var destination = sent?.Destinations.FirstOrDefault(d => d.DatabaseId == dbId);
            Check(destination?.Sent > 0, $"O PostgreSQL deveria receber registros (pendentes {destination?.Pending}, erro {destination?.LastError ?? "nenhum"}).");
            var pgRows = await storage.PreviewTableAsync(dbId, "History", 10);
            Check(pgRows.Error is null && pgRows.Rows.Count > 0, "A tabela History no PostgreSQL deveria ter linhas: " + pgRows.Error);
            Log($"Banco externo: PostgreSQL recebeu {destination?.Sent} registro(s); {destination?.Pending} pendente(s) no buffer.");
        }

        var status = await storage.GetStatusAsync();
        Log($"Histórico local: {status.Local.Records} registro(s), {status.Local.RecordsWritten} gravado(s), {status.Local.DroppedSamples} perdido(s); tabela {CustomTableName} com {custom?.TotalRows} linha(s).");
        Check(status.Local.DroppedSamples == 0, "Nenhuma leitura deveria ser perdida pela fila do gravador.");
    }

    private static async Task<StorageStatus?> WaitStatusAsync(IStorageRuntime storage, Func<StorageStatus, bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        StorageStatus? last = null;
        while (DateTime.UtcNow < deadline)
        {
            last = await storage.GetStatusAsync();
            if (condition(last))
            {
                return last;
            }

            await Task.Delay(500);
        }

        return last;
    }

    private async Task CaptureStorageAsync(IServiceProvider services, Window window, ShellViewModel shell)
    {
        shell.Open("database");
        await Task.Delay(2500);
        if (shell.SelectedDocument is DatabaseViewModel page)
        {
            await CaptureAsync(window, "50-banco-historico-local.png");
            page.ShowSection("external");
            await Task.Delay(800);
            await CaptureAsync(window, "51-banco-externos.png");
            page.ShowSection("tables");
            await Task.Delay(800);
            await CaptureAsync(window, "52-banco-tabelas.png");
            page.ShowSection("local");
        }
        else
        {
            RecordFailure("A página Banco de dados não abriu.");
        }

        var variables = await services.GetRequiredService<VariableService>().ListAsync();
        var stored = variables.FirstOrDefault(v => v.StoreHistory && v.Name.Contains("Modbus", StringComparison.Ordinal)) ?? variables.FirstOrDefault(v => v.StoreHistory);
        if (stored is not null)
        {
            var editor = services.GetRequiredService<VariableEditorViewModel>();
            await editor.InitializeAsync(stored, null);
            Check(editor.StoreHistory && editor.SelectedPolicy?.Value == StoragePolicy.Periodic, "O editor deveria mostrar o histórico periódico da variável.");
            await CaptureDialogAsync(new VariableEditorWindow { DataContext = editor, Owner = window }, "53-variavel-armazenamento.png", "StoreHistoryCheck");
        }

        var config = services.GetRequiredService<StorageConfigurationService>();
        var dbEditor = services.GetRequiredService<ExternalDatabaseEditorViewModel>();
        await dbEditor.InitializeAsync(_externalDatabaseId is { } dbId ? await config.GetDatabaseAsync(dbId) : null);
        if (_externalDatabaseId is not null)
        {
            // Etapa 10: "Testar conexão" no formulário, com a senha guardada (campo em branco = manter).
            await dbEditor.TestConnectionCommand.ExecuteAsync(null);
            Check(dbEditor.TestSucceeded == true, "Testar conexão no editor do banco: " + dbEditor.TestMessage);
            Log("Editor do banco: " + dbEditor.TestMessage);
        }

        await CaptureDialogAsync(new EditorDialogWindow { DataContext = dbEditor, Owner = window, Width = 820, Height = 780 }, "54-banco-externo-editor.png", "ConnectionTestSection");

        if (_customTableId is { } tableId && (await config.ListTablesAsync()).FirstOrDefault(t => t.Id == tableId) is { } table)
        {
            var tableEditor = services.GetRequiredService<StorageTableEditorViewModel>();
            await tableEditor.InitializeAsync(table);
            await CaptureDialogAsync(new EditorDialogWindow { DataContext = tableEditor, Owner = window, Width = 980, Height = 800 }, "55-tabela-personalizada.png");
        }

        // Uma segunda definição (desabilitada) só para mostrar a prévia dos comandos; nada é aplicado.
        var energy = variables.Where(v => v.Name is "Potência ativa" or "Tensão L1" or "Fator de potência")
            .Select(v => new StorageTableColumn(v.Id, SqlIdentifier.Suggest(v.Name))).ToList();
        var draft = await config.SaveTableAsync(new StorageTable { Name = "Linha 1 - Energia", TableName = PreviewTableName, IntervalMs = 5000, Columns = energy, Enabled = false });
        Check(draft.IsSuccess, "Criar definição para a prévia: " + draft.ErrorMessage);
        await Task.Delay(1000);
        var planVm = services.GetRequiredService<StructurePlanViewModel>();
        await planVm.InitializeAsync(null, "Histórico local");
        Check(planVm.HasChanges && planVm.Items.Any(i => i.Table == PreviewTableName && i.Action == StructureAction.Create), "A prévia deveria propor criar a tabela nova.");
        await CaptureDialogAsync(new EditorDialogWindow { DataContext = planVm, Owner = window, Width = 860, Height = 700 }, "56-previa-estrutura.png");
        var stillMissing = await services.GetRequiredService<IStorageRuntime>().InspectStructureAsync(null);
        Check(stillMissing.Items.Any(i => i.Table == PreviewTableName && i.Action == StructureAction.Create), "Abrir a prévia não pode criar a tabela.");

        var browser = services.GetRequiredService<TableBrowserViewModel>();
        await browser.InitializeAsync(null, "Histórico local");
        browser.SelectedTable = CustomTableName;
        await Task.Delay(1500);
        Check(browser.Rows?.Count > 0 && browser.Rows.Table?.Columns.Contains(StorageTable.TimestampColumn) == true,
            "O visualizador deveria mostrar as linhas da tabela personalizada escolhida.");
        await CaptureDialogAsync(new EditorDialogWindow { DataContext = browser, Owner = window, Width = 1100, Height = 720 }, "57-visualizar-tabela.png");
    }
}
