using System.Collections.ObjectModel;
using System.Globalization;
using CodeControl.Application.Devices;
using CodeControl.Application.Storage;
using CodeControl.Application.Variables;
using CodeControl.Core.Devices;
using CodeControl.Core.Modbus;
using CodeControl.Core.Mqtt;
using CodeControl.Core.Simulation;
using CodeControl.Core.Variables;
using CodeControl.Desktop.Converters;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels;

public sealed record DeviceOption(Guid Id, string Name, ProtocolType Protocol)
{
    public override string ToString() => Name;
}

public sealed partial class VariableEditorViewModel(VariableService variables, DeviceService devices, StorageConfigurationService storage) : ObservableObject
{
    private Variable? _original;

    public event EventHandler<bool>? CloseRequested;

    public Variable? Saved { get; private set; }

    public ObservableCollection<string> Errors { get; } = [];

    public ObservableCollection<DeviceOption> Devices { get; } = [];

    public IReadOnlyList<Option<DataType>> DataTypes { get; } =
        [.. Enum.GetValues<DataType>().Select(t => new Option<DataType>(t, t.ToString()))];

    public IReadOnlyList<Option<ScalingMode>> ScalingModes { get; } =
        [.. Enum.GetValues<ScalingMode>().Select(m => new Option<ScalingMode>(m, DisplayText.For(m)))];

    public IReadOnlyList<Option<SimulatorSignalType>> Signals { get; } =
        [.. Enum.GetValues<SimulatorSignalType>().Select(s => new Option<SimulatorSignalType>(s, DisplayText.For(s)))];

    [ObservableProperty]
    private string _windowTitle = "Nova variável";

    [ObservableProperty]
    private bool _isNew = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSimulator), nameof(IsModbus), nameof(IsRockwell), nameof(IsFieldDevice), nameof(WriteNote), nameof(IsMqtt), nameof(IsCalculated), nameof(AddressInfo), nameof(AddressIsValid), nameof(AddressHint), nameof(AddressLabel), nameof(MqttPreview))]
    private DeviceOption? _selectedDevice;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string? _description;

    [ObservableProperty]
    private string? _group;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNumeric), nameof(Preview), nameof(AddressInfo), nameof(AddressIsValid), nameof(MqttPreview))]
    private Option<DataType>? _selectedDataType;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AddressInfo), nameof(AddressIsValid), nameof(EffectiveAddress))]
    private string? _address;

    /// <summary>
    /// Tipo de registrador Modbus, com o código da função de leitura na frente (pedido do usuário). Com ele, o campo de
    /// endereço aceita só o número da tabela do fabricante. Valor nulo = numeração Modicon (40001, 30001...).
    /// </summary>
    public IReadOnlyList<Option<ModbusArea?>> ModbusAreas { get; } =
    [
        new(ModbusArea.HoldingRegister, "03 - Holding Register"),
        new(ModbusArea.InputRegister, "04 - Input Register"),
        new(ModbusArea.Coil, "01 - Coil"),
        new(ModbusArea.DiscreteInput, "02 - Discrete Input"),
        new(null, "Numeração Modicon (40001, 30001...)"),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AddressInfo), nameof(AddressIsValid), nameof(EffectiveAddress), nameof(AddressHint))]
    private Option<ModbusArea?>? _selectedModbusArea;

    /// <summary>Endereço que será gravado: no Modbus, tipo de registrador + número; nos demais protocolos, o texto digitado.</summary>
    public string? EffectiveAddress => IsModbus
        ? ModbusAddress.Compose(SelectedModbusArea is null ? ModbusArea.HoldingRegister : SelectedModbusArea.Value, Address)
        : Address;

    // ---------- MQTT (seção 13) ----------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MqttPreview))]
    private string? _jsonPath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MqttPreview))]
    private string? _timestampPath;

    [ObservableProperty]
    private bool _ignoreMissingField;

    [ObservableProperty]
    private string? _maxMessageAgeMs;

    [ObservableProperty]
    private string? _writeTopic;

    [ObservableProperty]
    private bool _writeRetain;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MqttPreview))]
    private string _samplePayload = "{\"temperatura\": 23.5, \"energia\": {\"ativa\": 1520.4}, \"ts\": \"2026-01-01T12:00:00Z\"}";

    public bool IsMqtt => SelectedDevice?.Protocol == ProtocolType.Mqtt;

    public string AddressLabel => IsMqtt ? "Tópico *" : IsCalculated ? "Expressão *" : IsModbus ? "Número do registrador *" : "Endereço";

    /// <summary>Resultado do decodificador do driver aplicado ao payload de exemplo: o mesmo código da aquisição.</summary>
    public string MqttPreview
    {
        get
        {
            if (!IsMqtt)
            {
                return string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(JsonPath) && !Core.Mqtt.JsonPath.TryParse(JsonPath, out _, out var pathError))
            {
                return $"Caminho inválido: {pathError}";
            }

            using var payload = MqttPayload.Parse(SamplePayload ?? string.Empty);
            var settings = new MqttVariableSettings { JsonPath = JsonPath, TimestampPath = TimestampPath };
            var result = MqttPayloadDecoder.Extract(payload, settings, SelectedDataType?.Value ?? DataType.Float64);
            if (result.Missing)
            {
                return "Campo ausente neste payload" + (IgnoreMissingField ? " (a variável mantém o último valor)." : " (a variável fica BAD).");
            }

            if (!result.Success)
            {
                return $"Erro: {result.Error}";
            }

            var value = PublicationPayload.ValueText(result.Value);
            return result.SourceTimestamp is { } ts
                ? $"Valor lido: {value}  ·  horário de origem {ts.ToLocalTime():dd/MM/yyyy HH:mm:ss}"
                : $"Valor lido: {value}";
        }
    }

    [ObservableProperty]
    private bool _allowWrite;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Preview))]
    private string? _unit;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Preview))]
    private string _decimals = "2";

    [ObservableProperty]
    private string? _minValue;

    [ObservableProperty]
    private string? _maxValue;

    [ObservableProperty]
    private string? _acquisitionIntervalMs;

    [ObservableProperty]
    private string? _staleTimeoutMs;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFactorOffset), nameof(IsLinear), nameof(Preview))]
    private Option<ScalingMode>? _selectedScaling;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Preview))]
    private string _factor = "1";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Preview))]
    private string _offset = "0";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Preview))]
    private string _rawMin = "0";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Preview))]
    private string _rawMax = "27648";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Preview))]
    private string _engineeringMin = "0";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Preview))]
    private string _engineeringMax = "100";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Preview))]
    private string _previewRaw = "13824";

    [ObservableProperty]
    private bool _enabled = true;

    [ObservableProperty]
    private Option<SimulatorSignalType>? _selectedSignal;

    [ObservableProperty]
    private string _simulationMin = "0";

    [ObservableProperty]
    private string _simulationMax = "100";

    [ObservableProperty]
    private string _simulationPeriod = "30";

    [ObservableProperty]
    private string _simulationFailureRate = "0";

    [ObservableProperty]
    private string? _auditInfo;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private bool _isSaving;

    public bool IsSimulator => SelectedDevice?.Protocol == ProtocolType.Simulator;

    public bool IsCalculated => SelectedDevice?.Protocol == ProtocolType.Calculated;

    public static string FunctionsHelp => "Operadores: + − * / % ^ · comparações < <= > >= = <> · lógicos e, ou, não (ou &&, ||, !). " +
        "Funções: se(cond; a; b), min, max, media, soma, abs, arred(x; casas), raiz, pot, piso, teto, limitar(x; mín; máx), " +
        "contador(cond) e horimetro(cond). Decimal com ponto (0.5); argumentos separados por ; ou ,.";

    public ObservableCollection<string> ReferenceOptions { get; } = [];

    [ObservableProperty]
    private string? _expressionStatus;

    [ObservableProperty]
    private bool _expressionValid;

    partial void OnAddressChanged(string? value)
    {
        if (!IsCalculated)
        {
            return;
        }

        ExpressionValid = Core.Calculations.CalculatedExpression.TryParse(value, out var parsed, out var error);
        ExpressionStatus = ExpressionValid
            ? parsed!.References.Count == 0 ? "Sintaxe correta (sem variáveis: valor constante)." : $"Sintaxe correta · usa {string.Join(", ", parsed.References.Select(r => "[" + r + "]"))}. Clique em Verificar para conferir os nomes."
            : error;
    }

    /// <summary>Confere nomes, ciclos e dependências com o cadastro atual (sem salvar).</summary>
    [RelayCommand]
    private async Task CheckExpressionAsync()
    {
        var problems = await variables.CheckExpressionAsync(_original?.Id ?? Guid.Empty, Address);
        ExpressionValid = problems.Count == 0;
        ExpressionStatus = ExpressionValid ? "Expressão válida: todas as variáveis existem e não há referência circular." : string.Join(" ", problems);
    }

    /// <summary>Acrescenta a referência escolhida ao fim da expressão.</summary>
    [RelayCommand]
    private void InsertReference(string? reference)
    {
        if (!string.IsNullOrEmpty(reference))
        {
            Address = string.IsNullOrWhiteSpace(Address) ? reference : Address.TrimEnd() + " " + reference;
        }
    }

    private async Task LoadReferenceOptionsAsync()
    {
        ReferenceOptions.Clear();
        var candidates = await variables.ReferenceCandidatesAsync();
        var duplicated = candidates.GroupBy(c => c.VariableName, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var c in candidates.Where(c => c.VariableId != _original?.Id).OrderBy(c => c.DeviceName, StringComparer.CurrentCulture).ThenBy(c => c.VariableName, StringComparer.CurrentCulture))
        {
            ReferenceOptions.Add(duplicated.Contains(c.VariableName) ? $"[{c.FullName}]" : $"[{c.VariableName}]");
        }
    }

    public bool IsModbus => SelectedDevice?.Protocol.IsModbus() == true;

    public bool IsRockwell => SelectedDevice?.Protocol == ProtocolType.EtherNetIp;

    /// <summary>Protocolos de campo com endereço interpretado e escrita opcional (Modbus e EtherNet/IP).</summary>
    public bool IsFieldDevice => IsModbus || IsRockwell;

    public string WriteNote => "Toda variável nasce somente leitura. Com a escrita liberada, usuários com permissão podem gravar valores (com confirmação e registro na auditoria). "
        + (IsRockwell ? "No CLP, a tag precisa permitir escrita externa (External Access = Read/Write); bits de inteiro são só leitura." : "Só bobinas e registradores de retenção aceitam escrita.");

    public string AddressHint => IsModbus
        ? SelectedModbusArea is { Value: null }
            ? "Número Modicon como no manual: 40001 = primeiro holding register, 30001 = primeiro input register. Sufixos opcionais: .3 (bit), #10 (texto), @CDAB (ordem de bytes)."
            : "Digite só o número do registrador, como na tabela do fabricante (começa em 0). Se a leitura vier deslocada, o manual conta a partir de 1: use o número menos 1. Sufixos opcionais: .3 (bit), #10 (texto), @CDAB (ordem de bytes)."
        : IsRockwell ? "Nome da tag: Velocidade, Contagem[3], Motor.Corrente, Program:Principal.Nivel ou bit de inteiro Status.5."
        : IsMqtt ? "Tópico assinado, ex.: fabrica/linha1/sensor1. Curingas: + (um nível) e # (vários níveis, só no final)."
        : IsCalculated ? "Ex.: [Tensão L1] * [Corrente L1] / 1000 · media([Temp 1]; [Temp 2]) · se([Nível] < 20; 1; 0). Variáveis entre colchetes: [Nome] ou [Dispositivo/Nome]."
        : "Opcional no simulador.";

    /// <summary>Interpretação do endereço Modbus, atualizada enquanto o usuário digita.</summary>
    public string? AddressInfo
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Address))
            {
                return null;
            }

            if (IsRockwell)
            {
                if (!Core.Rockwell.RockwellTagAddress.TryParse(Address, out var tag, out var tagError))
                {
                    return tagError;
                }

                var tagType = SelectedDataType?.Value ?? DataType.Float32;
                var tagProblem = tag.ValidateFor(tagType).FirstOrDefault();
                return tagProblem?.Message ?? (tag.Bit is null
                    ? $"Tag {tag.TagName} · tipo Logix {Core.Rockwell.RockwellTagAddress.LogixType(tagType)}"
                    : $"Bit {tag.Bit} da tag {tag.TagName} · somente leitura");
            }

            if (!IsModbus)
            {
                return null;
            }

            if (!ModbusAddress.TryParse(EffectiveAddress, out var parsed, out var error))
            {
                return error;
            }

            var type = SelectedDataType?.Value ?? DataType.UInt16;
            var problem = parsed.ValidateFor(type).FirstOrDefault();
            return problem?.Message ?? $"{parsed.Describe(type)}{(parsed.IsWritableArea ? string.Empty : " · somente leitura")}";
        }
    }

    public bool AddressIsValid => AddressInfo is null
        || (IsRockwell
            ? Core.Rockwell.RockwellTagAddress.TryParse(Address, out var t, out _) && !t.ValidateFor(SelectedDataType?.Value ?? DataType.Float32).Any()
            : ModbusAddress.TryParse(EffectiveAddress, out var a, out _) && !a.ValidateFor(SelectedDataType?.Value ?? DataType.UInt16).Any());

    public bool IsNumeric => SelectedDataType?.Value.IsNumeric() ?? false;

    public bool IsFactorOffset => SelectedScaling?.Value == ScalingMode.FactorOffset;

    public bool IsLinear => SelectedScaling?.Value == ScalingMode.Linear;

    /// <summary>Pré-visualização da conversão de engenharia com um valor bruto de exemplo.</summary>
    public string Preview
    {
        get
        {
            if (!IsNumeric)
            {
                return "Conversão de engenharia só se aplica a tipos numéricos.";
            }

            if (!FormParser.TryParseDouble(PreviewRaw, out var raw))
            {
                return "Informe um valor bruto numérico para testar.";
            }

            var probe = new Variable { ScalingMode = SelectedScaling?.Value ?? ScalingMode.None };
            if (!FormParser.TryParseDouble(Factor, out var factor) || !FormParser.TryParseDouble(Offset, out var offset) ||
                !FormParser.TryParseDouble(RawMin, out var rawMin) || !FormParser.TryParseDouble(RawMax, out var rawMax) ||
                !FormParser.TryParseDouble(EngineeringMin, out var engMin) || !FormParser.TryParseDouble(EngineeringMax, out var engMax))
            {
                return "Corrija os parâmetros de conversão.";
            }

            if (probe.ScalingMode == ScalingMode.Linear && rawMin == rawMax)
            {
                return "Bruto mínimo e máximo não podem ser iguais.";
            }

            probe.Factor = factor;
            probe.Offset = offset;
            probe.RawMin = rawMin;
            probe.RawMax = rawMax;
            probe.EngineeringMin = engMin;
            probe.EngineeringMax = engMax;
            var decimals = int.TryParse(Decimals, out var d) ? Math.Clamp(d, 0, 10) : 2;
            var result = EngineeringScaling.Apply(probe, raw);
            return $"Bruto {raw.ToString(CultureInfo.CurrentCulture)}  →  {result.ToString("N" + decimals, CultureInfo.CurrentCulture)} {Unit}".TrimEnd();
        }
    }

    public async Task InitializeAsync(Variable? variable, Guid? deviceId)
    {
        foreach (var device in await devices.ListAsync())
        {
            Devices.Add(new DeviceOption(device.Id, device.Name, device.Protocol));
        }

        SelectedDataType = DataTypes.First(t => t.Value == DataType.Float32);
        SelectedScaling = ScalingModes[0];
        SelectedSignal = Signals.First(s => s.Value == SimulatorSignalType.Sine);
        SelectedModbusArea = ModbusAreas[0];
        SelectedDevice = Devices.FirstOrDefault(d => d.Id == (variable?.DeviceId ?? deviceId)) ?? Devices.FirstOrDefault();
        _original = variable;
        await InitializeStorageAsync(variable);
        await LoadReferenceOptionsAsync();
        if (variable is null)
        {
            return;
        }

        IsNew = false;
        WindowTitle = $"Editar variável — {variable.Name}";
        Name = variable.Name;
        Description = variable.Description;
        Group = variable.Group;
        SelectedDataType = DataTypes.First(t => t.Value == variable.DataType);
        if (SelectedDevice?.Protocol.IsModbus() == true)
        {
            var (area, text) = ModbusAddress.Split(variable.Address);
            SelectedModbusArea = ModbusAreas.First(a => a.Value == area);
            Address = text;
        }
        else
        {
            Address = variable.Address;
        }

        AllowWrite = variable.AllowWrite;
        Unit = variable.Unit;
        Decimals = variable.Decimals.ToString(CultureInfo.CurrentCulture);
        MinValue = FormParser.Format(variable.MinValue);
        MaxValue = FormParser.Format(variable.MaxValue);
        AcquisitionIntervalMs = variable.AcquisitionIntervalMs?.ToString(CultureInfo.CurrentCulture);
        StaleTimeoutMs = variable.StaleTimeoutMs?.ToString(CultureInfo.CurrentCulture);
        SelectedScaling = ScalingModes.First(m => m.Value == variable.ScalingMode);
        Factor = FormParser.Format(variable.Factor);
        Offset = FormParser.Format(variable.Offset);
        RawMin = FormParser.Format(variable.RawMin);
        RawMax = FormParser.Format(variable.RawMax);
        EngineeringMin = FormParser.Format(variable.EngineeringMin);
        EngineeringMax = FormParser.Format(variable.EngineeringMax);
        Enabled = variable.Enabled;
        if (SelectedDevice?.Protocol == ProtocolType.Mqtt)
        {
            var mqtt = MqttVariableSettings.Read(variable.ProtocolSettingsJson);
            JsonPath = mqtt.JsonPath;
            TimestampPath = mqtt.TimestampPath;
            IgnoreMissingField = mqtt.IgnoreMissingField;
            MaxMessageAgeMs = mqtt.MaxMessageAgeMs?.ToString(CultureInfo.CurrentCulture);
            WriteTopic = mqtt.WriteTopic;
            WriteRetain = mqtt.WriteRetain;
        }

        if (variable.Simulation is { } sim)
        {
            SelectedSignal = Signals.First(s => s.Value == sim.Signal);
            SimulationMin = FormParser.Format(sim.Minimum);
            SimulationMax = FormParser.Format(sim.Maximum);
            SimulationPeriod = FormParser.Format(sim.PeriodSeconds);
            SimulationFailureRate = FormParser.Format(sim.FailureRatePercent);
        }

        AuditInfo = $"Criada em {variable.CreatedAt.ToLocalTime():dd/MM/yyyy HH:mm} · Alterada em {variable.UpdatedAt.ToLocalTime():dd/MM/yyyy HH:mm} · ID {variable.Id}";
    }

    private bool CanSave() => !IsSaving;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        var p = new FormParser();
        var variable = _original is null ? new Variable() : new Variable { Id = _original.Id };
        variable.DeviceId = SelectedDevice?.Id ?? Guid.Empty;
        variable.Name = Name;
        variable.Description = Description;
        variable.Group = Group;
        variable.DataType = SelectedDataType?.Value ?? DataType.Float32;
        variable.Address = EffectiveAddress;
        variable.Unit = Unit;
        variable.Decimals = p.Int(Decimals, "Casas decimais", 2);
        variable.MinValue = p.OptionalDouble(MinValue, "Valor mínimo");
        variable.MaxValue = p.OptionalDouble(MaxValue, "Valor máximo");
        variable.AcquisitionIntervalMs = p.OptionalInt(AcquisitionIntervalMs, "Intervalo de aquisição");
        variable.StaleTimeoutMs = p.OptionalInt(StaleTimeoutMs, "Limite sem atualização");
        variable.ScalingMode = SelectedScaling?.Value ?? ScalingMode.None;
        variable.Factor = p.Double(Factor, "Fator", 1);
        variable.Offset = p.Double(Offset, "Offset");
        variable.RawMin = p.Double(RawMin, "Bruto mínimo");
        variable.RawMax = p.Double(RawMax, "Bruto máximo");
        variable.EngineeringMin = p.Double(EngineeringMin, "Engenharia mínima");
        variable.EngineeringMax = p.Double(EngineeringMax, "Engenharia máxima");
        variable.Enabled = Enabled;

        ApplyStorage(variable, p);
        variable.AllowWrite = AllowWrite;

        // Alarmes chegam na etapa 7: o campo é preservado como estava.
        variable.AlarmsEnabled = _original?.AlarmsEnabled ?? false;

        variable.Simulation = IsSimulator
            ? new SimulatorSignalSettings(
                SelectedSignal?.Value ?? SimulatorSignalType.Sine,
                p.Double(SimulationMin, "Mínimo do sinal"),
                p.Double(SimulationMax, "Máximo do sinal", 100),
                p.Double(SimulationPeriod, "Período do sinal", 30),
                p.Double(SimulationFailureRate, "Taxa de falhas de leitura"))
            : _original?.Simulation;

        variable.ProtocolSettingsJson = IsMqtt
            ? new MqttVariableSettings
            {
                JsonPath = string.IsNullOrWhiteSpace(JsonPath) ? null : JsonPath.Trim(),
                TimestampPath = string.IsNullOrWhiteSpace(TimestampPath) ? null : TimestampPath.Trim(),
                IgnoreMissingField = IgnoreMissingField,
                MaxMessageAgeMs = p.OptionalInt(MaxMessageAgeMs, "Idade máxima da mensagem"),
                WriteTopic = string.IsNullOrWhiteSpace(WriteTopic) ? null : WriteTopic.Trim(),
                WriteRetain = WriteRetain,
            }.Write()
            : _original?.ProtocolSettingsJson;

        if (p.Errors.Count > 0)
        {
            ErrorList.Show(Errors, p.Errors);
            return;
        }

        IsSaving = true;
        try
        {
            var result = IsNew ? await variables.CreateAsync(variable) : await variables.UpdateAsync(variable);
            if (result.IsFailure)
            {
                ErrorList.Show(Errors, ErrorList.Messages(result));
                return;
            }

            Saved = result.Value;
            CloseRequested?.Invoke(this, true);
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);
}
