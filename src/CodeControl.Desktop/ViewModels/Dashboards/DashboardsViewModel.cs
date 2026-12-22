using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using CodeControl.Application.Configuration;
using CodeControl.Application.Dashboards;
using CodeControl.Application.Devices;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Core.Dashboards;
using CodeControl.Core.Devices;
using CodeControl.Core.Variables;
using CodeControl.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Dashboards;

/// <summary>Variável na lista de várias seleções (tabela de variáveis).</summary>
public sealed partial class SelectableVariable(Guid id, string text, bool selected, Action changed) : ObservableObject
{
    public Guid Id { get; } = id;

    public string Text { get; } = text;

    [ObservableProperty]
    private bool _isSelected = selected;

    partial void OnIsSelectedChanged(bool value) => changed();
}

/// <summary>
/// Dashboards personalizados (seção 21): vários dashboards, modo edição (paleta, arrastar, redimensionar,
/// propriedades), visualização, tela cheia e rotação automática. Valores ao vivo vêm do motor (snapshots);
/// gráfico histórico, horímetro e contador consultam o histórico a cada 30 s. Nada fala com equipamentos.
/// </summary>
public sealed partial class DashboardsViewModel : DocumentViewModel, IDisposable
{
    public const double Snap = 10;
    private int _ownOperations;

    private readonly DashboardService _service;
    private readonly DeviceService _devices;
    private readonly VariableService _variables;
    private readonly IRuntimeClient _runtime;
    private readonly IStorageRuntime _storage;
    private readonly IDashboardImageStore _images;
    private readonly IDialogService _dialogs;
    private readonly CatalogRefresh _refresh;
    private readonly DispatcherTimer _historyTimer;
    private readonly DispatcherTimer _rotationTimer;
    private Dictionary<Guid, Variable> _variableMap = [];
    private Dictionary<Guid, Device> _deviceMap = [];
    private bool _historyBusy;

    public DashboardsViewModel(
        DashboardService service, DeviceService devices, VariableService variables, IRuntimeClient runtime, IStorageRuntime storage,
        IDashboardImageStore images, IDialogService dialogs, IConfigurationChangeNotifier notifier)
        : base("dashboards", "Dashboards", "\uE8A9")
    {
        _service = service;
        _devices = devices;
        _variables = variables;
        _runtime = runtime;
        _storage = storage;
        _images = images;
        _dialogs = dialogs;
        _refresh = new CatalogRefresh(notifier, ReloadCatalogAsync);
        _service.Changed += OnServiceChanged;
        _historyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _historyTimer.Tick += async (_, _) => await RefreshHistoryAsync();
        _rotationTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _rotationTimer.Tick += (_, _) => RotateNext();
        _selectedRotation = RotationOptions[1];
        _selectedCanvasSize = CanvasSizes[0];
    }

    /// <summary>A view abre a janela de tela cheia (precisa de uma Window; o view model não cria janelas).</summary>
    public event EventHandler? FullScreenRequested;

    public ObservableCollection<Dashboard> Dashboards { get; } = [];

    public ObservableCollection<WidgetViewModel> Widgets { get; } = [];

    public ObservableCollection<Option<Guid?>> VariableOptions { get; } = [];

    public ObservableCollection<Option<Guid?>> DeviceOptions { get; } = [];

    public ObservableCollection<SelectableVariable> TableVariables { get; } = [];

    public IReadOnlyList<WidgetKindInfo> Palette => WidgetCatalog.All;

    public IReadOnlyList<string> Colors => DashboardOptions.Palette;

    public IReadOnlyList<Option<Core.Storage.ConditionOperator>> Operators => DashboardOptions.Operators;

    public IReadOnlyList<Option<int>> Periods => DashboardOptions.Periods;

    public IReadOnlyList<Option<int>> RotationOptions { get; } =
    [
        new(10, "10 s"),
        new(20, "20 s"),
        new(30, "30 s"),
        new(60, "1 min"),
        new(120, "2 min"),
        new(300, "5 min"),
    ];

    public IReadOnlyList<Option<(double W, double H)>> CanvasSizes { get; } =
    [
        new((1600, 900), "1600 × 900 (16:9)"),
        new((1920, 1080), "1920 × 1080 (Full HD)"),
        new((1280, 720), "1280 × 720 (HD)"),
        new((1280, 1024), "1280 × 1024 (5:4)"),
        new((1024, 768), "1024 × 768 (4:3)"),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDashboard), nameof(ShowEmpty), nameof(CanvasWidth), nameof(CanvasHeight))]
    [NotifyCanExecuteChangedFor(nameof(EditCommand), nameof(DuplicateCommand), nameof(DeleteCommand), nameof(FullScreenCommand))]
    private Dashboard? _selectedDashboard;

    public bool HasDashboard => SelectedDashboard is not null;

    public bool ShowEmpty => SelectedDashboard is null;

    public double CanvasWidth => SelectedDashboard?.CanvasWidth ?? 1600;

    public double CanvasHeight => SelectedDashboard?.CanvasHeight ?? 900;

    public bool CanEdit => _service.CanEdit;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsViewing))]
    [NotifyCanExecuteChangedFor(nameof(EditCommand), nameof(SaveCommand), nameof(DiscardCommand), nameof(NewCommand), nameof(DuplicateCommand), nameof(DeleteCommand), nameof(FullScreenCommand))]
    private bool _isEditing;

    public bool IsViewing => !IsEditing;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private bool _isDirty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private WidgetViewModel? _selectedWidget;

    public bool HasSelection => SelectedWidget is not null;

    [ObservableProperty]
    private string _dashboardName = string.Empty;

    [ObservableProperty]
    private bool _includeInRotation = true;

    [ObservableProperty]
    private Option<(double W, double H)> _selectedCanvasSize;

    [ObservableProperty]
    private bool _rotationEnabled;

    [ObservableProperty]
    private Option<int> _selectedRotation;

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    private bool? _messageSuccess;

    public ObservableCollection<string> Errors { get; } = [];

    protected override async Task LoadAsync()
    {
        await ReloadCatalogAsync();
        await ReloadDashboardsAsync(null);
        _historyTimer.Start();
    }

    public override void Close()
    {
        _historyTimer.Stop();
        _rotationTimer.Stop();
    }

    public void Dispose()
    {
        _historyTimer.Stop();
        _rotationTimer.Stop();
        _refresh.Dispose();
        _service.Changed -= OnServiceChanged;
    }

    /// <summary>
    /// Mudança feita por outra tela/janela: recarrega. As desta própria tela (criar, salvar, duplicar, excluir) já
    /// recarregam por conta própria; recarregar de novo depois, de forma atrasada, apagaria o que o usuário
    /// começou a editar no dashboard recém-criado.
    /// </summary>
    private void OnServiceChanged(object? sender, EventArgs e)
    {
        if (_ownOperations > 0 || IsEditing)
        {
            return;
        }

        System.Windows.Application.Current?.Dispatcher.InvokeAsync(async () =>
        {
            if (_ownOperations == 0 && !IsEditing)
            {
                await ReloadDashboardsAsync(SelectedDashboard?.Id);
            }
        });
    }

    private async Task<T> OwnAsync<T>(Func<Task<T>> operation)
    {
        _ownOperations++;
        try
        {
            return await operation();
        }
        finally
        {
            _ownOperations--;
        }
    }

    private async Task ReloadCatalogAsync()
    {
        var devices = await _devices.ListAsync();
        var variables = await _variables.ListAsync();
        _deviceMap = devices.ToDictionary(d => d.Id);
        _variableMap = variables.ToDictionary(v => v.Id);
        VariableOptions.Clear();
        VariableOptions.Add(new Option<Guid?>(null, "(nenhuma)"));
        foreach (var v in variables.OrderBy(v => _deviceMap.GetValueOrDefault(v.DeviceId)?.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            VariableOptions.Add(new Option<Guid?>(v.Id, $"{_deviceMap.GetValueOrDefault(v.DeviceId)?.Name ?? "—"} · {v.Name}"));
        }

        DeviceOptions.Clear();
        DeviceOptions.Add(new Option<Guid?>(null, "(nenhum)"));
        foreach (var d in devices.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            DeviceOptions.Add(new Option<Guid?>(d.Id, d.Name));
        }

        RebuildTableVariables();
    }

    private async Task ReloadDashboardsAsync(Guid? select)
    {
        var all = await _service.ListAsync();
        Dashboards.Clear();
        foreach (var d in all)
        {
            Dashboards.Add(d);
        }

        SelectedDashboard = Dashboards.FirstOrDefault(d => d.Id == select) ?? Dashboards.FirstOrDefault();
    }

    partial void OnSelectedDashboardChanged(Dashboard? value)
    {
        LoadWidgets(value);
    }

    private void LoadWidgets(Dashboard? dashboard)
    {
        SelectedWidget = null;
        Widgets.Clear();
        Errors.Clear();
        if (dashboard is null)
        {
            return;
        }

        foreach (var w in dashboard.Widgets)
        {
            Widgets.Add(CreateWidget(w));
        }

        DashboardName = dashboard.Name;
        IncludeInRotation = dashboard.IncludeInRotation;
        SelectedCanvasSize = CanvasSizes.FirstOrDefault(c => c.Value.W == dashboard.CanvasWidth && c.Value.H == dashboard.CanvasHeight) ?? CanvasSizes[0];
        IsDirty = false;
        Refresh();
        _ = RefreshHistoryAsync();
    }

    private WidgetViewModel CreateWidget(DashboardWidget model)
    {
        var vm = new WidgetViewModel(model, MarkDirty);
        if (model.Kind == WidgetKind.Image)
        {
            vm.ImagePath = _images.Resolve(model.ImageFile);
        }

        return vm;
    }

    private void MarkDirty()
    {
        if (IsEditing)
        {
            IsDirty = true;
        }
    }

    partial void OnDashboardNameChanged(string value)
    {
        if (IsEditing && SelectedDashboard is { } d && d.Name != value)
        {
            d.Name = value;
            MarkDirty();
        }
    }

    partial void OnIncludeInRotationChanged(bool value)
    {
        if (IsEditing && SelectedDashboard is { } d && d.IncludeInRotation != value)
        {
            d.IncludeInRotation = value;
            MarkDirty();
        }
    }

    partial void OnSelectedCanvasSizeChanged(Option<(double W, double H)> value)
    {
        if (IsEditing && SelectedDashboard is { } d && (d.CanvasWidth != value.Value.W || d.CanvasHeight != value.Value.H))
        {
            d.CanvasWidth = value.Value.W;
            d.CanvasHeight = value.Value.H;
            foreach (var w in Widgets)
            {
                Clamp(w);
            }

            OnPropertyChanged(nameof(CanvasWidth));
            OnPropertyChanged(nameof(CanvasHeight));
            MarkDirty();
        }
    }

    partial void OnSelectedWidgetChanged(WidgetViewModel? oldValue, WidgetViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
        }

        if (newValue is not null)
        {
            newValue.IsSelected = true;
        }

        RebuildTableVariables();
    }

    private void RebuildTableVariables()
    {
        TableVariables.Clear();
        if (SelectedWidget is not { UsesVariableList: true } widget)
        {
            return;
        }

        foreach (var option in VariableOptions.Where(o => o.Value is not null))
        {
            var id = option.Value!.Value;
            TableVariables.Add(new SelectableVariable(id, option.Text, widget.Model.VariableIds.Contains(id), () =>
            {
                widget.Model.VariableIds = [.. TableVariables.Where(t => t.IsSelected).Select(t => t.Id)];
                MarkDirty();
                Refresh();
            }));
        }
    }

    partial void OnRotationEnabledChanged(bool value) => UpdateRotation();

    partial void OnSelectedRotationChanged(Option<int> value) => UpdateRotation();

    private void UpdateRotation()
    {
        _rotationTimer.Stop();
        if (RotationEnabled && !IsEditing)
        {
            _rotationTimer.Interval = TimeSpan.FromSeconds(SelectedRotation.Value);
            _rotationTimer.Start();
        }
    }

    /// <summary>Próximo dashboard marcado para rotação (mantém o atual se só houver um).</summary>
    public void RotateNext()
    {
        if (IsEditing)
        {
            return;
        }

        var rotation = Dashboards.Where(d => d.IncludeInRotation).ToList();
        if (rotation.Count < 2)
        {
            return;
        }

        var index = SelectedDashboard is null ? -1 : rotation.IndexOf(SelectedDashboard);
        SelectedDashboard = rotation[(index + 1) % rotation.Count];
    }

    // ---------- Atualização ao vivo ----------

    public override void Refresh()
    {
        if (Widgets.Count == 0)
        {
            return;
        }

        var ctx = new LiveContext(
            _runtime.GetVariableSnapshots().ToDictionary(s => s.VariableId),
            _runtime.GetDeviceStatuses().ToDictionary(s => s.DeviceId),
            _variableMap,
            _deviceMap,
            DateTimeOffset.Now);
        foreach (var widget in Widgets)
        {
            widget.Update(ctx);
        }
    }

    /// <summary>Consulta o histórico dos componentes que precisam (agrupados por período).</summary>
    public async Task RefreshHistoryAsync()
    {
        if (_historyBusy)
        {
            return;
        }

        var targets = Widgets.Where(w => w.NeedsHistory && w.VariableId is not null).ToList();
        if (targets.Count == 0)
        {
            return;
        }

        _historyBusy = true;
        try
        {
            var now = DateTimeOffset.Now;
            foreach (var group in targets.GroupBy(w => w.PeriodMinutes))
            {
                var ids = group.Select(w => w.VariableId!.Value).Distinct().ToList();
                var from = now.AddMinutes(-group.Key);
                var result = await _storage.QueryHistoryAsync(new HistoryQuery(ids, from, now, null, 600));
                foreach (var widget in group)
                {
                    widget.ApplyHistory(result.Error is null ? result.Series.FirstOrDefault(s => s.VariableId == widget.VariableId) : null, now);
                }
            }

            Refresh();
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
        {
            ShowMessage(false, $"Não foi possível consultar o histórico dos componentes: {ex.Message}");
        }
        finally
        {
            _historyBusy = false;
        }
    }

    // ---------- Dashboards ----------

    private bool CanStartEdit() => CanEdit && !IsEditing && SelectedDashboard is not null;

    private bool CanManage() => CanEdit && !IsEditing;

    private bool CanManageSelected() => CanEdit && !IsEditing && SelectedDashboard is not null;

    [RelayCommand(CanExecute = nameof(CanManage))]
    private async Task NewAsync()
    {
        var name = "Novo dashboard";
        for (var i = 2; Dashboards.Any(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)); i++)
        {
            name = $"Novo dashboard {i}";
        }

        var result = await OwnAsync(() => _service.SaveAsync(new Dashboard { Name = name }));
        if (result.IsFailure)
        {
            ShowMessage(false, result.ErrorMessage);
            return;
        }

        await ReloadDashboardsAsync(result.Value.Id);
        Edit();
        ShowMessage(true, "Dashboard criado. Adicione componentes pela paleta à esquerda e clique em Salvar.");
    }

    [RelayCommand(CanExecute = nameof(CanManageSelected))]
    private async Task DuplicateAsync()
    {
        var result = await OwnAsync(() => _service.DuplicateAsync(SelectedDashboard!.Id));
        if (result.IsFailure)
        {
            ShowMessage(false, result.ErrorMessage);
            return;
        }

        await ReloadDashboardsAsync(result.Value.Id);
        ShowMessage(true, $"Dashboard duplicado como \"{result.Value.Name}\".");
    }

    [RelayCommand(CanExecute = nameof(CanManageSelected))]
    private async Task DeleteAsync()
    {
        var dashboard = SelectedDashboard!;
        if (!_dialogs.Confirm("Excluir dashboard", $"Excluir o dashboard \"{dashboard.Name}\"? Os dados das variáveis não são afetados.", "Excluir", danger: true))
        {
            return;
        }

        var result = await OwnAsync(() => _service.DeleteAsync(dashboard.Id));
        ShowMessage(result.IsSuccess, result.IsSuccess ? $"Dashboard \"{dashboard.Name}\" excluído." : result.ErrorMessage);
        await ReloadDashboardsAsync(null);
    }

    [RelayCommand(CanExecute = nameof(CanStartEdit))]
    private void Edit()
    {
        IsEditing = true;
        IsDirty = false;
        UpdateRotation();
    }

    private bool CanSave() => IsEditing && IsDirty;

    [RelayCommand(CanExecute = nameof(CanSave))]
    public async Task<bool> SaveAsync()
    {
        if (SelectedDashboard is not { } dashboard)
        {
            return false;
        }

        dashboard.Widgets = [.. Widgets.Select(w => w.Model)];
        var result = await OwnAsync(() => _service.SaveAsync(dashboard));
        Errors.Clear();
        if (result.IsFailure)
        {
            foreach (var e in result.Errors)
            {
                Errors.Add(e.Message);
            }

            ShowMessage(false, "O dashboard não foi salvo. Corrija os itens indicados.");
            return false;
        }

        IsDirty = false;
        IsEditing = false;
        UpdateRotation();
        ShowMessage(true, $"Dashboard \"{dashboard.Name}\" salvo.");
        await ReloadDashboardsAsync(dashboard.Id);
        return true;
    }

    private bool CanDiscard() => IsEditing;

    [RelayCommand(CanExecute = nameof(CanDiscard))]
    private async Task DiscardAsync()
    {
        if (IsDirty && !_dialogs.Confirm("Descartar alterações", "Descartar as alterações deste dashboard?", "Descartar", danger: true))
        {
            return;
        }

        var id = SelectedDashboard?.Id;
        IsEditing = false;
        IsDirty = false;
        Errors.Clear();
        UpdateRotation();
        await ReloadDashboardsAsync(id);
    }

    private bool CanFullScreen() => HasDashboard && !IsEditing;

    [RelayCommand(CanExecute = nameof(CanFullScreen))]
    private void FullScreen() => FullScreenRequested?.Invoke(this, EventArgs.Empty);

    // ---------- Componentes ----------

    [RelayCommand]
    private void AddWidget(WidgetKindInfo info)
    {
        if (!IsEditing || SelectedDashboard is null)
        {
            return;
        }

        var offset = (Widgets.Count % 8) * 30;
        var model = new DashboardWidget
        {
            Kind = info.Kind,
            Width = info.Width,
            Height = info.Height,
            X = 20 + offset,
            Y = 20 + offset,
            FontSize = info.Kind switch
            {
                WidgetKind.Text => 32,
                WidgetKind.VariableTable or WidgetKind.CommunicationIndicator => 18,
                _ => 30,
            },
            PeriodMinutes = info.Kind is WidgetKind.HourMeter or WidgetKind.Counter ? 1440 : info.Kind == WidgetKind.RealtimeChart ? 5 : 60,
            Text = info.Kind == WidgetKind.Text ? "Texto" : null,
        };
        if (info.Kind == WidgetKind.Thermometer)
        {
            model.Color = "#EF4444";
        }

        var vm = CreateWidget(model);
        Clamp(vm);
        Widgets.Add(vm);
        SelectedWidget = vm;
        MarkDirty();
        Refresh();
    }

    [RelayCommand]
    private void DeleteWidget()
    {
        if (SelectedWidget is { } w && IsEditing)
        {
            Widgets.Remove(w);
            SelectedWidget = null;
            MarkDirty();
        }
    }

    [RelayCommand]
    private void DuplicateWidget()
    {
        if (SelectedWidget is { } w && IsEditing)
        {
            var copy = CreateWidget(w.Model.Clone());
            Clamp(copy);
            Widgets.Add(copy);
            SelectedWidget = copy;
            MarkDirty();
            Refresh();
        }
    }

    [RelayCommand]
    private void BringToFront()
    {
        if (SelectedWidget is { } w && IsEditing && Widgets.IndexOf(w) < Widgets.Count - 1)
        {
            Widgets.Move(Widgets.IndexOf(w), Widgets.Count - 1);
            MarkDirty();
        }
    }

    [RelayCommand]
    private void SendToBack()
    {
        if (SelectedWidget is { } w && IsEditing && Widgets.IndexOf(w) > 0)
        {
            Widgets.Move(Widgets.IndexOf(w), 0);
            MarkDirty();
        }
    }

    [RelayCommand]
    private void AddColorRule() => SelectedWidget?.AddColorRule();

    [RelayCommand]
    private void RemoveColorRule(ColorRuleViewModel rule) => SelectedWidget?.RemoveColorRule(rule);

    [RelayCommand]
    private async Task ChooseImageAsync()
    {
        if (SelectedWidget is not { UsesImage: true } widget)
        {
            return;
        }

        var path = _dialogs.OpenFile("Escolher imagem", "Imagens (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg");
        if (path is null)
        {
            return;
        }

        await ImportImageAsync(widget, path);
    }

    public async Task<bool> ImportImageAsync(WidgetViewModel widget, string path)
    {
        ArgumentNullException.ThrowIfNull(widget);
        var result = await _images.ImportAsync(path);
        if (result.IsFailure)
        {
            ShowMessage(false, result.ErrorMessage);
            return false;
        }

        widget.Model.ImageFile = result.Value;
        widget.ImagePath = _images.Resolve(result.Value);
        MarkDirty();
        return true;
    }

    [RelayCommand]
    private void Select(WidgetViewModel? widget)
    {
        if (IsEditing)
        {
            SelectedWidget = widget;
        }
    }

    /// <summary>Move o componente selecionado (arrastar), com grade de <see cref="Snap"/> e sem sair da área.</summary>
    public void MoveBy(WidgetViewModel widget, double dx, double dy, bool snap)
    {
        ArgumentNullException.ThrowIfNull(widget);
        if (!IsEditing)
        {
            return;
        }

        widget.X = Math.Clamp(Round(widget.X + dx, snap), 0, CanvasWidth - widget.Width);
        widget.Y = Math.Clamp(Round(widget.Y + dy, snap), 0, CanvasHeight - widget.Height);
    }

    public void ResizeBy(WidgetViewModel widget, double dw, double dh, bool snap)
    {
        ArgumentNullException.ThrowIfNull(widget);
        if (!IsEditing)
        {
            return;
        }

        widget.Width = Math.Clamp(Round(widget.Width + dw, snap), DashboardWidget.MinSize, CanvasWidth - widget.X);
        widget.Height = Math.Clamp(Round(widget.Height + dh, snap), DashboardWidget.MinSize, CanvasHeight - widget.Y);
    }

    private static double Round(double value, bool snap) => snap ? Math.Round(value / Snap) * Snap : Math.Round(value);

    private void Clamp(WidgetViewModel w)
    {
        w.Width = Math.Min(w.Width, CanvasWidth);
        w.Height = Math.Min(w.Height, CanvasHeight);
        w.X = Math.Clamp(w.X, 0, CanvasWidth - w.Width);
        w.Y = Math.Clamp(w.Y, 0, CanvasHeight - w.Height);
    }

    private void ShowMessage(bool success, string? message)
    {
        MessageSuccess = success;
        Message = message;
    }

    [RelayCommand]
    private void DismissMessage() => Message = null;
}
