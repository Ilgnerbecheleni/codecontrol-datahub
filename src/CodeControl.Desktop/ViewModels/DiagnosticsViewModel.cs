using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using CodeControl.Contracts;
using CodeControl.Core.Devices;
using CodeControl.Desktop.Converters;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CodeControl.Desktop.ViewModels;

public sealed record DeviceDiagnosticRow(
    string Name, string Protocol, DeviceConnectionState State, string StateText, string LastCommunication,
    string ResponseTime, string Reads, string Errors, string SuccessRate, string LastError, string Endpoint, string Traffic, string TrafficDetails);

/// <summary>Central de diagnóstico: processo, fila de aquisição e estado de cada dispositivo (dados reais).</summary>
public sealed partial class DiagnosticsViewModel(IRuntimeClient runtime) : DocumentViewModel("diagnostics", "Diagnósticos", "\uE9D9")
{
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly DateTimeOffset _processStart = DateTimeOffset.Now;
    private TimeSpan _lastCpu;
    private DateTime _lastSample;

    public ObservableCollection<DeviceDiagnosticRow> Devices { get; } = [];

    [ObservableProperty]
    private string _cpuText = "—";

    [ObservableProperty]
    private string _memoryText = "—";

    [ObservableProperty]
    private string _managedMemoryText = "—";

    [ObservableProperty]
    private string _threadsText = "—";

    [ObservableProperty]
    private string _uptimeText = "—";

    [ObservableProperty]
    private string _acquisitionText = "—";

    [ObservableProperty]
    private string _acquisitionUptimeText = "—";

    [ObservableProperty]
    private string _rateText = "—";

    [ObservableProperty]
    private string _totalsText = "—";

    [ObservableProperty]
    private string _queueText = "—";

    [ObservableProperty]
    private double _queueFraction;

    [ObservableProperty]
    private string _droppedText = "0";

    [ObservableProperty]
    private string _workersText = "0";

    [ObservableProperty]
    private string _hostText = runtime.HostDescription;

    [ObservableProperty]
    private string _processTitle = runtime.HostKind == RuntimeHostKind.Service ? "PROCESSO DA INTERFACE" : "PROCESSO";

    [ObservableProperty]
    private string _connectionModeText = "—";

    [ObservableProperty]
    private string _connectionStateText = "—";

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private string _endpointText = "—";

    [ObservableProperty]
    private string _serverProcessText = "—";

    [ObservableProperty]
    private string _roundTripText = "—";

    [ObservableProperty]
    private string _connectionErrorText = "—";

    public override void Refresh()
    {
        _process.Refresh();
        var now = DateTime.UtcNow;
        var cpu = _process.TotalProcessorTime;
        if (_lastSample != default)
        {
            var elapsed = (now - _lastSample).TotalMilliseconds * Environment.ProcessorCount;
            var percent = elapsed <= 0 ? 0 : (cpu - _lastCpu).TotalMilliseconds / elapsed * 100;
            CpuText = $"{percent:N1} %";
        }

        _lastCpu = cpu;
        _lastSample = now;
        MemoryText = ShellViewModel.FormatBytes(_process.WorkingSet64);
        ManagedMemoryText = ShellViewModel.FormatBytes(GC.GetTotalMemory(false));
        ThreadsText = _process.Threads.Count.ToString(CultureInfo.CurrentCulture);
        UptimeText = FormatSpan(DateTimeOffset.Now - _processStart);

        RefreshConnection();

        var stats = runtime.GetStatistics();
        AcquisitionText = DisplayText.For(stats.State);
        AcquisitionUptimeText = stats.StartedAt is { } started ? FormatSpan(DateTimeOffset.UtcNow - started) : "—";
        RateText = $"{stats.ReadsPerSecond:N0} leituras/s";
        TotalsText = $"{stats.TotalReads:N0} leituras · {stats.TotalErrors:N0} falhas";
        QueueText = $"{stats.QueueLength:N0} / {stats.QueueCapacity:N0}";
        QueueFraction = stats.QueueCapacity == 0 ? 0 : (double)stats.QueueLength / stats.QueueCapacity;
        DroppedText = stats.DroppedSamples.ToString("N0", CultureInfo.CurrentCulture);
        WorkersText = stats.ActiveWorkers.ToString(CultureInfo.CurrentCulture);

        var rows = runtime.GetDeviceStatuses()
            .OrderBy(s => s.DeviceName, StringComparer.CurrentCultureIgnoreCase)
            .Select(s => new DeviceDiagnosticRow(
                s.DeviceName,
                s.Protocol.DisplayName(),
                s.State,
                DisplayText.For(s.State),
                s.LastCommunication?.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture) ?? "—",
                s.LastResponseTimeMs is { } ms ? $"{ms:N1} ms" : "—",
                s.TotalReads.ToString("N0", CultureInfo.CurrentCulture),
                s.TotalErrors.ToString("N0", CultureInfo.CurrentCulture),
                s.TotalReads + s.TotalErrors == 0 ? "—" : $"{s.SuccessRate:N1} %",
                s.LastError ?? "—",
                s.Endpoint ?? "—",
                s.Traffic is { } t ? $"{t.Requests:N0} · {t.Timeouts:N0} · {t.Exceptions:N0}" : "—",
                s.Traffic is { } d
                    ? $"Requisições {d.Requests:N0}, respostas {d.Responses:N0}, timeouts {d.Timeouts:N0}, exceções do equipamento {d.Exceptions:N0}. Enviados {ShellViewModel.FormatBytes(d.BytesSent)}, recebidos {ShellViewModel.FormatBytes(d.BytesReceived)}.{(d.LastException is { } e ? " Última exceção: " + e : string.Empty)}"
                    : "Este protocolo não informa contadores de tráfego."))
            .ToList();
        if (!rows.SequenceEqual(Devices))
        {
            Devices.Clear();
            foreach (var row in rows)
            {
                Devices.Add(row);
            }
        }
    }

    private void RefreshConnection()
    {
        var info = runtime.GetConnectionInfo();
        HostText = runtime.HostDescription;
        ConnectionModeText = info.Kind == RuntimeHostKind.Service ? "Serviço do Windows" : "Integrado à interface";
        IsConnected = info.IsConnected;
        ConnectionStateText = info.IsConnected ? "Conectado" : "Desconectado — tentando reconectar";
        EndpointText = info.Endpoint;
        ServerProcessText = info.ServerProcessId is { } pid
            ? $"PID {pid}{(info.ServerVersion is { } v ? $" · v{v}" : string.Empty)}"
            : "—";
        RoundTripText = info.Kind == RuntimeHostKind.Embedded
            ? "local (sem IPC)"
            : $"{(info.LastRoundTripMs is { } rtt ? $"{rtt:N1} ms" : "—")} · {info.Reconnects:N0}";
        ConnectionErrorText = info.LastError ?? "—";
    }

    private static string FormatSpan(TimeSpan span) =>
        span.TotalDays >= 1 ? $"{(int)span.TotalDays}d {span:hh\\:mm\\:ss}" : span.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
}
