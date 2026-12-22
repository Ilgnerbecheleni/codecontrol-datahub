using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CodeControl.Application.Security;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Licensing;
using CodeControl.Core.Users;
using CodeControl.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels.Licensing;

public sealed record LicenseFeatureRow(string Name, bool Included)
{
    public string Mark => Included ? "\uE73E" : "\uE711";
}

public sealed record EditionColumn(string Name, string Variables, string Devices, string Features, bool Current);

/// <summary>Licenciamento (seção 30): edição em uso, recursos disponíveis, código da máquina e ativação.</summary>
public sealed partial class LicensingViewModel : DocumentViewModel
{
    private static readonly CultureInfo C = CultureInfo.CurrentCulture;
    private readonly ILicenseProvider _licenses;
    private readonly IUserSession _session;
    private readonly IDialogService _dialogs;

    public LicensingViewModel(ILicenseProvider licenses, IUserSession session, IDialogService dialogs)
        : base("licensing", "Licenciamento", "\uE8D7")
    {
        _licenses = licenses;
        _session = session;
        _dialogs = dialogs;
    }

    public ObservableCollection<LicenseFeatureRow> Features { get; } = [];

    public ObservableCollection<EditionColumn> Editions { get; } = [];

    public bool CanActivate => _session.Can(Permission.ManageSettings);

    [ObservableProperty]
    private string _editionName = "…";

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private bool _isTrial;

    [ObservableProperty]
    private bool _isLimited;

    [ObservableProperty]
    private string _machineCode = string.Empty;

    [ObservableProperty]
    private string _customerText = "—";

    [ObservableProperty]
    private string _expiresText = "—";

    [ObservableProperty]
    private string _devicesText = string.Empty;

    [ObservableProperty]
    private string _variablesText = string.Empty;

    [ObservableProperty]
    private string _limitWarning = string.Empty;

    [ObservableProperty]
    private string _licenseText = string.Empty;

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    private bool _messageSuccess = true;

    protected override Task LoadAsync() => ReloadAsync();

    [RelayCommand]
    public async Task ReloadAsync()
    {
        try
        {
            Apply(await _licenses.GetStatusAsync());
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or TimeoutException)
        {
            Show(false, "Não foi possível consultar a licença no serviço: " + ex.Message);
        }
    }

    [RelayCommand]
    private void CopyMachineCode()
    {
        if (_dialogs.CopyText(MachineCode))
        {
            Show(true, $"Código da máquina {MachineCode} copiado. Envie ao fornecedor para receber a licença.");
        }
    }

    [RelayCommand]
    private void LoadFile()
    {
        if (_dialogs.OpenFile("Abrir licença", "Licença do CodeControl DataHub (*.cclic)|*.cclic|Texto (*.txt)|*.txt|Todos os arquivos|*.*") is { } path)
        {
            try
            {
                LicenseText = File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Show(false, $"Não foi possível ler {Path.GetFileName(path)}: {ex.Message}");
            }
        }
    }

    [RelayCommand]
    public async Task ActivateAsync()
    {
        if (string.IsNullOrWhiteSpace(LicenseText))
        {
            Show(false, "Cole a chave de ativação (começa com CCDH-LIC-1.) ou carregue o arquivo .cclic.");
            return;
        }

        try
        {
            var result = await _licenses.ActivateAsync(LicenseText, _session.Current?.UserName ?? "?");
            Show(result.Success, result.Message);
            Apply(result.Status);
            if (result.Success)
            {
                LicenseText = string.Empty;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or TimeoutException)
        {
            Show(false, "Falha ao ativar no serviço: " + ex.Message);
        }
    }

    [RelayCommand]
    private void DismissMessage() => Message = null;

    private void Apply(LicenseStatus s)
    {
        EditionName = s.Edition.DisplayName();
        StatusText = s.Message;
        IsTrial = s.Edition is LicenseEdition.Trial or LicenseEdition.Development;
        IsLimited = s.OverDeviceLimit || s.OverVariableLimit || !s.Valid;
        MachineCode = s.MachineCode;
        CustomerText = s.Customer ?? (s.Edition == LicenseEdition.Development ? "Desenvolvimento" : "Sem licença ativada");
        ExpiresText = s.ExpiresAt is { } e ? e.AddSeconds(-1).ToLocalTime().ToString("dd/MM/yyyy", C) : s.Edition is LicenseEdition.Free or LicenseEdition.Development ? "—" : "Sem prazo";
        DevicesText = Usage(s.DevicesUsed, s.Limits.MaxDevices);
        VariablesText = Usage(s.VariablesUsed, s.Limits.MaxVariables);
        LimitWarning = s.OverDeviceLimit || s.OverVariableLimit
            ? "O cadastro passa do limite da edição: os itens mais recentes ficam fora da aquisição (nada é apagado; o histórico e a exportação continuam)."
            : string.Empty;

        Features.Clear();
        foreach (var f in Enum.GetValues<LicenseFeature>())
        {
            Features.Add(new LicenseFeatureRow(f.DisplayName(), s.Limits.Has(f)));
        }

        Editions.Clear();
        foreach (var edition in new[] { LicenseEdition.Free, LicenseEdition.Starter, LicenseEdition.Professional, LicenseEdition.Enterprise })
        {
            var l = LicenseEditions.Of(edition);
            Editions.Add(new EditionColumn(
                edition.DisplayName(),
                l.MaxVariables?.ToString("N0", C) ?? "Personalizado",
                l.MaxDevices?.ToString("N0", C) ?? (edition == LicenseEdition.Enterprise ? "Personalizado" : "Sem limite"),
                l.Features.Count == 0 ? "Recursos básicos" : string.Join(", ", l.Features.Select(Short)),
                edition == s.Edition));
        }
    }

    private static string Short(LicenseFeature f) => f switch
    {
        LicenseFeature.ExternalDatabases => "bancos externos",
        LicenseFeature.Alarms => "alarmes",
        LicenseFeature.MqttRepublish => "republicação MQTT",
        LicenseFeature.Reports => "relatórios",
        LicenseFeature.CalculatedVariables => "calculadas",
        _ => "protocolos avançados",
    };

    private static string Usage(int used, int? max) => max is { } m ? $"{used.ToString("N0", C)} de {m.ToString("N0", C)}" : $"{used.ToString("N0", C)} (sem limite)";

    private void Show(bool success, string? message)
    {
        MessageSuccess = success;
        Message = message;
    }
}
