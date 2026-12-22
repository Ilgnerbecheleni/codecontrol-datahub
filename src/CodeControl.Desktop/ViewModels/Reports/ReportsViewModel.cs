using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using CodeControl.Application.Reports;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Reports;
using CodeControl.Desktop.Services;
using CodeControl.Desktop.ViewModels.Mqtt;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Reports;

public sealed class ReportRow(ReportDefinition r, ReportSchedule? schedule, string group)
{
    private static readonly CultureInfo C = CultureInfo.CurrentCulture;

    public ReportDefinition Report { get; } = r;

    public string Name => Report.Name;

    public string Format => Report.Format switch { ReportFormat.Xlsx => "Excel", ReportFormat.Csv => "CSV", _ => "PDF" };

    public string FormatDetail => ReportDefinition.FormatName(Report.Format);

    public string Period => ReportDefinition.PeriodName(Report.Period);

    public string Schedule => Report.Enabled ? Report.DescribeSchedule() : "Desativado";

    public string Variables => Report.VariableIds.Count.ToString(C);

    public string Email => group;

    public string NextRun => schedule?.NextRun?.ToLocalTime().ToString("dd/MM HH:mm", C) ?? "—";

    public string LastRun => schedule?.LastRun is { } t ? t.ToLocalTime().ToString("dd/MM HH:mm", C) + (schedule.LastSuccess == false ? " · falhou" : "") : "nunca";

    /// <summary>ok, warn, off (cor da última geração).</summary>
    public string LastKind => schedule?.LastSuccess switch { true => "ok", false => "warn", _ => "off" };
}

public sealed class ReportRunRow(ReportRun run)
{
    private static readonly CultureInfo C = CultureInfo.CurrentCulture;

    public ReportRun Run { get; } = run;

    public string Started => Run.StartedAt.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss", C);

    public string Name => Run.ReportName;

    public string Trigger => Run.Trigger;

    public string Period => $"{Run.From.ToLocalTime():dd/MM HH:mm} – {Run.To.ToLocalTime():dd/MM HH:mm}";

    public string Result => Run.FinishedAt is null ? "Gerando…" : Run.Success ? (Run.Emailed ? "Gerado · e-mail na fila" : "Gerado") : "Falhou";

    public string Kind => Run.FinishedAt is null ? "off" : Run.Success && Run.Error is null ? "ok" : "warn";

    public string Size => Run.FileBytes <= 0 ? "" : Run.FileBytes < 1024 * 1024 ? $"{Run.FileBytes / 1024.0:0.#} KB" : $"{Run.FileBytes / 1024.0 / 1024.0:0.#} MB";

    public string Detail => Run.Error ?? (Run.FilePath is { } p ? Path.GetFileName(p) : "");

    public bool CanOpen => Run.FilePath is { } p && File.Exists(p);
}

/// <summary>Relatórios programados (seção 22): cadastro, gerar agora e histórico das gerações feitas pelo motor.</summary>
public sealed partial class ReportsViewModel : DocumentViewModel
{
    private readonly ReportService _reports;
    private readonly INotificationGroupRepository _groups;
    private readonly IDialogService _dialogs;

    public ReportsViewModel(ReportService reports, INotificationGroupRepository groups, IDialogService dialogs)
        : base("reports", "Relatórios", "\uE8A5")
    {
        _reports = reports;
        _groups = groups;
        _dialogs = dialogs;
    }

    public ObservableCollection<ReportRow> Reports { get; } = [];

    public ObservableCollection<ReportRunRow> Runs { get; } = [];

    public bool CanManage => _reports.CanManage;

    public bool CanRun => _reports.CanRun;

    [ObservableProperty]
    private ReportRow? _selectedReport;

    [ObservableProperty]
    private ReportRunRow? _selectedRun;

    [ObservableProperty]
    private string _folder = string.Empty;

    [ObservableProperty]
    private string _summaryText = string.Empty;

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    private bool _messageSuccess = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunNowCommand))]
    private bool _isRunning;

    protected override Task LoadAsync() => ReloadAsync();

    [RelayCommand]
    public async Task ReloadAsync()
    {
        try
        {
            var groups = (await _groups.ListAsync()).ToDictionary(g => g.Id, g => g.Name);
            var status = await _reports.GetStatusAsync();
            var schedules = status.Schedules.ToDictionary(s => s.ReportId);
            var selected = SelectedReport?.Report.Id;
            Reports.Clear();
            foreach (var r in (await _reports.ListAsync()).OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var group = r.NotificationGroupId is { } g ? groups.GetValueOrDefault(g, "grupo excluído") : "—";
                Reports.Add(new ReportRow(r, schedules.GetValueOrDefault(r.Id), group));
            }

            SelectedReport = Reports.FirstOrDefault(r => r.Report.Id == selected) ?? Reports.FirstOrDefault();
            Folder = status.Directory;
            Runs.Clear();
            foreach (var run in await _reports.GetRunsAsync(200))
            {
                Runs.Add(new ReportRunRow(run));
            }

            var scheduled = Reports.Count(r => r.Report.Enabled && r.Report.Schedule != ReportScheduleKind.Manual);
            SummaryText = $"{Reports.Count} relatório(s) · {scheduled} programado(s)" + (status.Running ? "" : " · motor de relatórios parado");
            if (status.LastError is { } error)
            {
                Show(false, "Agendador de relatórios: " + error);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or TimeoutException)
        {
            Show(false, "Não foi possível consultar os relatórios no motor: " + ex.Message);
        }
    }

    [RelayCommand]
    private async Task NewReportAsync()
    {
        if (await _dialogs.EditAsync<ReportEditorViewModel>(vm => vm.InitializeAsync(null), 860, 760) is { } vm)
        {
            Show(true, $"Relatório \"{vm.Name.Trim()}\" criado.");
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private async Task EditReportAsync(ReportRow? row)
    {
        if (row is not null && await _dialogs.EditAsync<ReportEditorViewModel>(vm => vm.InitializeAsync(row.Report), 860, 760) is not null)
        {
            Show(true, $"Relatório \"{row.Name}\" alterado.");
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private async Task DeleteReportAsync(ReportRow? row)
    {
        if (row is null || !_dialogs.Confirm("Excluir relatório", $"Excluir o relatório \"{row.Name}\"? Os arquivos já gerados continuam na pasta.", "Excluir", danger: true))
        {
            return;
        }

        var result = await _reports.DeleteAsync(row.Report.Id);
        Show(result.IsSuccess, result.IsSuccess ? $"Relatório \"{row.Name}\" excluído." : result.ErrorMessage);
        await ReloadAsync();
    }

    private bool CanRunNow(ReportRow? row) => !IsRunning;

    [RelayCommand(CanExecute = nameof(CanRunNow))]
    public async Task RunNowAsync(ReportRow? row)
    {
        row ??= SelectedReport;
        if (row is null)
        {
            return;
        }

        IsRunning = true;
        try
        {
            var result = await _reports.RunNowAsync(row.Report.Id);
            if (result.IsFailure)
            {
                Show(false, result.ErrorMessage);
            }
            else
            {
                var run = result.Value;
                Show(run.Success, run.Success
                    ? $"\"{row.Name}\" gerado: {Path.GetFileName(run.FilePath)}." + (run.Error is { } warn ? " " + warn : run.Emailed ? " O e-mail com o anexo foi para a fila de envio." : "")
                    : $"\"{row.Name}\" não foi gerado: {run.Error}");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or TimeoutException)
        {
            Show(false, "Falha ao gerar o relatório: " + ex.Message);
        }
        finally
        {
            IsRunning = false;
        }

        await ReloadAsync();
    }

    [RelayCommand]
    private void OpenFile(ReportRunRow? row)
    {
        if (row?.Run.FilePath is not { } path || !File.Exists(path))
        {
            Show(false, "O arquivo não existe mais (removido pelo prazo de guarda ou apagado da pasta).");
            return;
        }

        Shell(path);
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (!string.IsNullOrWhiteSpace(Folder))
        {
            Directory.CreateDirectory(Folder);
            Shell(Folder);
        }
    }

    [RelayCommand]
    private void DismissMessage() => Message = null;

    private void Shell(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Show(false, $"O Windows não conseguiu abrir \"{path}\": {ex.Message}");
        }
    }

    private void Show(bool success, string? message)
    {
        MessageSuccess = success;
        Message = message;
    }
}

public sealed partial class ReportVariableItem(Guid id, string name, string device, string? unit, bool isChecked) : ObservableObject
{
    public Guid Id { get; } = id;

    public string Name { get; } = name;

    public string Device { get; } = device;

    /// <summary>" (°C)", ou vazio quando a variável não tem unidade.</summary>
    public string UnitText { get; } = string.IsNullOrWhiteSpace(unit) ? string.Empty : $" ({unit})";

    [ObservableProperty]
    private bool _isChecked = isChecked;
}

/// <summary>Editor de relatório: variáveis (só as que gravam histórico), período, formato, agendamento e e-mail.</summary>
public sealed partial class ReportEditorViewModel(ReportService reports, IVariableRepository variables, IDeviceRepository devices, INotificationGroupRepository groups)
    : ObservableObject, IEditorDialog
{
    private ReportDefinition? _original;

    public event EventHandler<bool>? CloseRequested;

    public string Glyph => "\uE8A5";

    public string SaveText => "Salvar relatório";

    public ObservableCollection<string> Errors { get; } = [];

    ICommand IEditorDialog.SaveCommand => SaveCommand;

    ICommand IEditorDialog.CancelCommand => CancelCommand;

    public ObservableCollection<ReportVariableItem> Variables { get; } = [];

    public IReadOnlyList<Option<ReportPeriod>> Periods { get; } = [.. Enum.GetValues<ReportPeriod>().Select(p => new Option<ReportPeriod>(p, ReportDefinition.PeriodName(p)))];

    public IReadOnlyList<Option<ReportFormat>> Formats { get; } = [.. Enum.GetValues<ReportFormat>().Select(f => new Option<ReportFormat>(f, ReportDefinition.FormatName(f)))];

    public IReadOnlyList<Option<ReportScheduleKind>> Schedules { get; } =
    [
        new(ReportScheduleKind.Manual, "Só manual (botão Gerar agora)"),
        new(ReportScheduleKind.Daily, "Todo dia"),
        new(ReportScheduleKind.Weekly, "Toda semana"),
        new(ReportScheduleKind.Monthly, "Todo mês"),
    ];

    public IReadOnlyList<Option<DayOfWeek>> Days { get; } =
        [.. new[] { System.DayOfWeek.Monday, System.DayOfWeek.Tuesday, System.DayOfWeek.Wednesday, System.DayOfWeek.Thursday, System.DayOfWeek.Friday, System.DayOfWeek.Saturday, System.DayOfWeek.Sunday }
            .Select(d => new Option<DayOfWeek>(d, CultureInfo.GetCultureInfo("pt-BR").DateTimeFormat.GetDayName(d)))];

    public IReadOnlyList<int> MonthDays { get; } = [.. Enumerable.Range(1, 28)];

    public ObservableCollection<Option<Guid?>> Groups { get; } = [];

    [ObservableProperty]
    private string _windowTitle = "Novo relatório";

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string? _description;

    [ObservableProperty]
    private bool _enabled = true;

    [ObservableProperty]
    private Option<ReportPeriod>? _period;

    [ObservableProperty]
    private Option<ReportFormat>? _format;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsScheduled), nameof(IsWeekly), nameof(IsMonthly))]
    private Option<ReportScheduleKind>? _schedule;

    [ObservableProperty]
    private string _time = "06:00";

    [ObservableProperty]
    private Option<DayOfWeek>? _dayOfWeek;

    [ObservableProperty]
    private int _dayOfMonth = 1;

    [ObservableProperty]
    private string _intervalMinutes = "0";

    [ObservableProperty]
    private string _keepDays = "90";

    [ObservableProperty]
    private Option<Guid?>? _group;

    [ObservableProperty]
    private string _filter = string.Empty;

    [ObservableProperty]
    private string _selectionText = string.Empty;

    public bool IsScheduled => Schedule?.Value is not (null or ReportScheduleKind.Manual);

    public bool IsWeekly => Schedule?.Value == ReportScheduleKind.Weekly;

    public bool IsMonthly => Schedule?.Value == ReportScheduleKind.Monthly;

    public bool HasVariables => Variables.Count > 0;

    public async Task InitializeAsync(ReportDefinition? report)
    {
        _original = report;
        var r = report?.Clone() ?? new ReportDefinition();
        var deviceNames = (await devices.ListAsync()).ToDictionary(d => d.Id, d => d.Name);
        var selected = r.VariableIds.ToHashSet();
        foreach (var v in (await variables.ListAsync()).Where(v => v.StoreHistory || selected.Contains(v.Id))
                     .OrderBy(v => deviceNames.GetValueOrDefault(v.DeviceId, "?"), StringComparer.CurrentCultureIgnoreCase)
                     .ThenBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var item = new ReportVariableItem(v.Id, v.Name, deviceNames.GetValueOrDefault(v.DeviceId, "?"), v.Unit, selected.Contains(v.Id));
            item.PropertyChanged += (_, _) => UpdateSelection();
            Variables.Add(item);
        }

        Groups.Add(new Option<Guid?>(null, "Não enviar por e-mail"));
        foreach (var g in (await groups.ListAsync()).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            Groups.Add(new Option<Guid?>(g.Id, g.Enabled ? $"{g.Name} ({g.Recipients.Count} destinatário(s))" : $"{g.Name} (desativado)"));
        }

        if (report is not null)
        {
            WindowTitle = $"Editar relatório — {report.Name}";
        }

        Name = r.Name;
        Description = r.Description;
        Enabled = r.Enabled;
        Period = Periods.First(p => p.Value == r.Period);
        Format = Formats.First(f => f.Value == r.Format);
        Schedule = Schedules.First(s => s.Value == r.Schedule);
        Time = r.Time;
        DayOfWeek = Days.First(d => d.Value == r.DayOfWeek);
        DayOfMonth = r.DayOfMonth;
        IntervalMinutes = r.IntervalMinutes.ToString(CultureInfo.CurrentCulture);
        KeepDays = r.KeepDays.ToString(CultureInfo.CurrentCulture);
        Group = Groups.FirstOrDefault(g => g.Value == r.NotificationGroupId) ?? Groups[0];
        OnPropertyChanged(nameof(HasVariables));
        UpdateSelection();
    }

    partial void OnFilterChanged(string value)
    {
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(Variables);
        view.Filter = string.IsNullOrWhiteSpace(value)
            ? null
            : o => o is ReportVariableItem v && (v.Name.Contains(value, StringComparison.CurrentCultureIgnoreCase) || v.Device.Contains(value, StringComparison.CurrentCultureIgnoreCase));
    }

    private void UpdateSelection() =>
        SelectionText = $"{Variables.Count(v => v.IsChecked)} de no máximo {ReportDefinition.MaxVariables} variáveis escolhidas";

    [RelayCommand]
    private async Task SaveAsync()
    {
        Errors.Clear();
        if (!int.TryParse(IntervalMinutes, NumberStyles.Integer, CultureInfo.CurrentCulture, out var interval) || interval < 0)
        {
            Errors.Add("Intervalo das linhas: informe um número inteiro de minutos (0 = automático).");
            return;
        }

        if (!int.TryParse(KeepDays, NumberStyles.Integer, CultureInfo.CurrentCulture, out var keep) || keep < 0)
        {
            Errors.Add("Guardar arquivos: informe um número inteiro de dias (0 = guardar sempre).");
            return;
        }

        var report = _original?.Clone() ?? new ReportDefinition();
        report.Name = Name;
        report.Description = Description;
        report.Enabled = Enabled;
        report.VariableIds = [.. Variables.Where(v => v.IsChecked).Select(v => v.Id)];
        report.Period = Period?.Value ?? ReportPeriod.Yesterday;
        report.Format = Format?.Value ?? ReportFormat.Pdf;
        report.Schedule = Schedule?.Value ?? ReportScheduleKind.Manual;
        report.Time = Time?.Trim() ?? string.Empty;
        report.DayOfWeek = DayOfWeek?.Value ?? System.DayOfWeek.Monday;
        report.DayOfMonth = DayOfMonth;
        report.IntervalMinutes = interval;
        report.KeepDays = keep;
        report.NotificationGroupId = Group?.Value;
        var result = await reports.SaveAsync(report);
        if (result.IsFailure)
        {
            ErrorList.Show(Errors, ErrorList.Messages(result));
            return;
        }

        CloseRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);
}
