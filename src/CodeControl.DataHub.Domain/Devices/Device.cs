using CodeControl.DataHub.Domain.Common;
using CodeControl.DataHub.Domain.Connections;
using CodeControl.DataHub.Domain.Variables;

namespace CodeControl.DataHub.Domain.Devices;

/// <summary>
/// Raiz do agregado: device, suas variáveis e sua configuração de conexão.
/// Toda alteração passa por aqui, então as invariantes valem sempre:
/// nomes de variáveis únicos, endereços compatíveis com o protocolo e
/// device ativo só com conexão configurada.
/// A unicidade do nome do device envolve outros agregados e fica na camada Application.
/// </summary>
public sealed class Device : Entity<DeviceId>
{
    public const int MaxNameLength = 100;
    public const int MaxTypeLength = 50;
    public const int MaxMetadataEntries = 50;
    public static readonly TimeSpan MinReadInterval = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan MaxReadInterval = TimeSpan.FromHours(1);

    private readonly List<Variable> _variables = [];
    private Dictionary<string, string> _metadata = [];

    private Device(DeviceId id, string name, string type, ProtocolType protocol, TimeSpan readInterval)
    {
        Id = id;
        Name = name;
        Type = type;
        Protocol = protocol;
        ReadInterval = readInterval;
        Status = DeviceStatus.Inactive;
    }

    /// <summary>Usado só pelo EF Core ao materializar do banco.</summary>
    private Device()
    {
        Name = null!;
        Type = null!;
    }

    public string Name { get; private set; }

    public string Type { get; private set; }

    /// <summary>Imutável: trocar o protocolo invalidaria todos os endereços.</summary>
    public ProtocolType Protocol { get; }

    public TimeSpan ReadInterval { get; private set; }

    public DeviceStatus Status { get; private set; }

    public ConnectionSettings? Connection { get; private set; }

    public IReadOnlyDictionary<string, string> Metadata => _metadata;

    public IReadOnlyList<Variable> Variables => _variables;

    /// <summary>Cria um device sempre Inactive: cadastrar nunca conecta.</summary>
    public static Result<Device> Create(
        string name,
        string type,
        ProtocolType protocol,
        TimeSpan readInterval,
        IReadOnlyDictionary<string, string>? metadata = null,
        DeviceId? id = null)
    {
        var errors = ValidateDetails(name, type, readInterval, metadata).ToList();
        if (!Enum.IsDefined(protocol))
        {
            errors.Add(Error.Validation("device.protocol", "Protocolo inválido."));
        }

        if (errors.Count > 0)
        {
            return Result<Device>.Failure(errors);
        }

        var device = new Device(id ?? DeviceId.New(), name.Trim(), type.Trim(), protocol, readInterval);
        device._metadata = CopyMetadata(metadata);
        return device;
    }

    public Result UpdateDetails(
        string name, string type, TimeSpan readInterval, IReadOnlyDictionary<string, string>? metadata)
    {
        var result = Result.FromErrors(ValidateDetails(name, type, readInterval, metadata));
        if (result.IsSuccess)
        {
            Name = name.Trim();
            Type = type.Trim();
            ReadInterval = readInterval;
            _metadata = CopyMetadata(metadata);
        }

        return result;
    }

    /// <summary>Configura a conexão e revalida as variáveis contra ela (ex.: endereço inicial).</summary>
    public Result ConfigureConnection(ConnectionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Protocol != Protocol)
        {
            return Error.Validation(
                "connection.protocol", $"A conexão é de {settings.Protocol}, mas o device usa {Protocol}.");
        }

        var result = Result.FromErrors(_variables.SelectMany(v => ValidateVariable(v.ToDefinition(), settings, v.Id)));
        if (result.IsSuccess)
        {
            Connection = settings;
        }

        return result;
    }

    public Result Activate()
    {
        var errors = new List<Error>();
        if (Connection is null)
        {
            errors.Add(Error.Validation("device.connection", "Configure a conexão antes de ativar o device."));
        }

        if (_variables.Count == 0)
        {
            errors.Add(Error.Validation("device.variables", "Cadastre pelo menos uma variável antes de ativar o device."));
        }

        if (errors.Count > 0)
        {
            return Result.Failure(errors);
        }

        Status = DeviceStatus.Active;
        return Result.Success();
    }

    public void Deactivate() => Status = DeviceStatus.Inactive;

    public Result<Variable> AddVariable(VariableDefinition definition, VariableId? id = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var errors = ValidateVariable(definition, Connection, except: null).ToList();
        if (errors.Count > 0)
        {
            return Result<Variable>.Failure(errors);
        }

        var variable = Variable.Create(id ?? VariableId.New(), definition);
        _variables.Add(variable);
        return variable;
    }

    public Result<Variable> UpdateVariable(VariableId id, VariableDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var variable = FindVariable(id);
        if (variable is null)
        {
            return VariableNotFound(id);
        }

        var errors = ValidateVariable(definition, Connection, except: id).ToList();
        if (errors.Count > 0)
        {
            return Result<Variable>.Failure(errors);
        }

        variable.Apply(definition);
        return variable;
    }

    public Result RemoveVariable(VariableId id)
    {
        var variable = FindVariable(id);
        if (variable is null)
        {
            return VariableNotFound(id);
        }

        if (Status == DeviceStatus.Active && _variables.Count == 1)
        {
            return Error.Conflict("device.variables", "Um device ativo precisa de pelo menos uma variável. Desative-o antes.");
        }

        _variables.Remove(variable);
        return Result.Success();
    }

    public Variable? FindVariable(VariableId id) => _variables.Find(v => v.Id == id);

    private static Error VariableNotFound(VariableId id) =>
        Error.NotFound("variable.notFound", $"Variável {id} não encontrada.");

    private IEnumerable<Error> ValidateVariable(
        VariableDefinition definition, ConnectionSettings? connection, VariableId? except)
    {
        foreach (var error in VariableRules.Validate(definition, Protocol, connection))
        {
            yield return error;
        }

        var name = definition.Name?.Trim();
        if (!string.IsNullOrEmpty(name) &&
            _variables.Exists(v => v.Id != except && string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            yield return Error.Conflict("variable.name", $"Já existe uma variável chamada '{name}' neste device.");
        }
    }

    private static IEnumerable<Error> ValidateDetails(
        string name, string type, TimeSpan readInterval, IReadOnlyDictionary<string, string>? metadata)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > MaxNameLength)
        {
            yield return Error.Validation("device.name", $"O nome é obrigatório e deve ter até {MaxNameLength} caracteres.");
        }

        if (string.IsNullOrWhiteSpace(type) || type.Trim().Length > MaxTypeLength)
        {
            yield return Error.Validation("device.type", $"O tipo é obrigatório e deve ter até {MaxTypeLength} caracteres.");
        }

        if (readInterval < MinReadInterval || readInterval > MaxReadInterval)
        {
            yield return Error.Validation(
                "device.readInterval", $"O intervalo de leitura deve estar entre {MinReadInterval} e {MaxReadInterval}.");
        }

        if (metadata is not null)
        {
            if (metadata.Count > MaxMetadataEntries)
            {
                yield return Error.Validation("device.metadata", $"Máximo de {MaxMetadataEntries} metadados.");
            }

            if (metadata.Keys.Any(string.IsNullOrWhiteSpace))
            {
                yield return Error.Validation("device.metadata", "Chaves de metadados não podem ser vazias.");
            }
        }
    }

    private static Dictionary<string, string> CopyMetadata(IReadOnlyDictionary<string, string>? metadata) =>
        metadata is null ? [] : metadata.ToDictionary(kv => kv.Key.Trim(), kv => kv.Value, StringComparer.OrdinalIgnoreCase);
}
