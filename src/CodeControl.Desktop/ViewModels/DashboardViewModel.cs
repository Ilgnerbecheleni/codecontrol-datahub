using System.Collections.ObjectModel;
using System.Globalization;
using CodeControl.Contracts;
using CodeControl.Core.Devices;
using CodeControl.Core.Values;
using CodeControl.Desktop.Converters;
using CodeControl.Desktop.Services;
using CodeControl.Infrastructure.Paths;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels;

public sealed record ProtocolShare(string Name, int Count, double Fraction);

public sealed record ProblemDevice(string Name, string State, DeviceConnectionState RawState, string LastError);

public sealed record RecentEvent(string Time, LogSeverity Severity, string Message);

/// <summary>Painel inicial: indicadores calculados a partir do motor e do cadastro reais.</summary>
public sealed partial class DashboardViewModel : DocumentViewModel
{
    private readonly IRuntimeClient _runtime;
    private readonly RuntimeTrend _trend;
    private readonly ILogFeed _logFeed;
    private readonly AppPaths _paths;
    private readonly INavigatorAccessor _navigator;
    private readonly IDialogService _dialogs;
    private int _refreshCount;

    public DashboardViewModel(IRuntimeClient runtime, RuntimeTrend trend, ILogFeed logFeed, AppPaths paths, INavigatorAccessor navigator, IDialogService dialogs)
        : base("overview", "Visão geral", "\uE80F")
    {
        _runtime = runtime;
        _trend = trend;
        _logFeed = logFeed;
        _paths = paths;
        _navigator = navigator;
        _dialogs = dialogs;
    }

    public ObservableCollection<ProtocolShare> Protocols { get; } = [];

    public ObservableCollection<ProblemDevice> ProblemDevices { get; } = [];

    public ObservableCollection<RecentEvent> RecentEvents { get; } = [];

    [ObservableProperty]
    private IReadOnlyList<double> _rateSeries = [];

    [ObservableProperty]
    private IReadOnlyList<double> _errorSeries = [];

    [ObservableProperty]
    private int _totalDevices;

    [ObservableProperty]
    private int _onlineDevices;

    [ObservableProperty]
    private int _offlineDevices;

    [ObservableProperty]
    private int _totalVariables;

    [ObservableProperty]
    private int _failingVariables;

    [ObservableProperty]
    private string _readsPerSecond = "0";

    [ObservableProperty]
    private string _totalReads = "0";

    [ObservableProperty]
    private string _storageUsed = "—";

    [ObservableProperty]
    private string _acquisitionText = string.Empty;

    [ObservableProperty]
    private bool _isEmpty = true;

    [ObservableProperty]
    private bool _hasProblems;

    public override void Refresh()
    {
        var statuses = _runtime.GetDeviceStatuses();
        var snapshots = _runtime.GetVariableSnapshots();
        var stats = _runtime.GetStatistics();

        TotalDevices = statuses.Count;
        OnlineDevices = statuses.Count(s => s.State == DeviceConnectionState.Connected);
        OfflineDevices = statuses.Count(s => s.State is not (DeviceConnectionState.Connected or DeviceConnectionState.Disabled));
        TotalVariables = snapshots.Count;
        FailingVariables = snapshots.Count(s => s.Quality is DataQuality.Bad or DataQuality.Disconnected or DataQuality.Stale);
        ReadsPerSecond = stats.ReadsPerSecond.ToString("N0", CultureInfo.CurrentCulture);
        TotalReads = stats.TotalReads.ToString("N0", CultureInfo.CurrentCulture);
        AcquisitionText = DisplayText.For(stats.State);
        IsEmpty = TotalDevices == 0;
        RateSeries = _trend.ReadsPerSecond;
        ErrorSeries = _trend.ErrorsPerSample;

        // Listas menos voláteis: a cada 2 s.
        if (_refreshCount++ % 4 != 0)
        {
            return;
        }

        Sync(Protocols, statuses.GroupBy(s => s.Protocol)
            .OrderByDescending(g => g.Count())
            .Select(g => new ProtocolShare(g.Key.DisplayName(), g.Count(), statuses.Count == 0 ? 0 : (double)g.Count() / statuses.Count)));

        Sync(ProblemDevices, statuses
            .Where(s => s.State is DeviceConnectionState.Faulted or DeviceConnectionState.Reconnecting || (s.TotalErrors > 0 && s.LastError is not null))
            .OrderBy(s => s.State == DeviceConnectionState.Faulted ? 0 : 1)
            .Take(8)
            .Select(s => new ProblemDevice(s.DeviceName, DisplayText.For(s.State), s.State, s.LastError ?? string.Empty)));
        HasProblems = ProblemDevices.Count > 0;

        Sync(RecentEvents, _logFeed.Snapshot()
            .Where(e => e.Severity >= LogSeverity.Information)
            .Reverse()
            .Take(8)
            .Select(e => new RecentEvent(e.Timestamp.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture), e.Severity, e.Message)));

        if (_refreshCount % 40 == 1)
        {
            _ = Task.Run(() => _paths.MeasureUsedBytes()).ContinueWith(
                t => StorageUsed = ShellViewModel.FormatBytes(t.Result),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion,
                TaskScheduler.FromCurrentSynchronizationContext());
        }
    }

    [RelayCommand]
    private void Open(string key) => _navigator.Navigator?.Open(key);

    [RelayCommand]
    private async Task NewDeviceAsync()
    {
        if (await _dialogs.EditDeviceAsync(null) is not null)
        {
            _navigator.Navigator?.Open("devices");
        }
    }

    [RelayCommand]
    private async Task NewVariableAsync()
    {
        if (await _dialogs.EditVariableAsync(null, null) is not null)
        {
            _navigator.Navigator?.Open("variables");
        }
    }

    private static void Sync<T>(ObservableCollection<T> target, IEnumerable<T> source)
    {
        var items = source.ToList();
        if (items.SequenceEqual(target))
        {
            return;
        }

        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }
}

/// <summary>Acesso tardio ao navegador (a janela principal), evitando dependência circular no DI.</summary>
public interface INavigatorAccessor
{
    INavigator? Navigator { get; set; }
}

public sealed class NavigatorAccessor : INavigatorAccessor
{
    public INavigator? Navigator { get; set; }
}
