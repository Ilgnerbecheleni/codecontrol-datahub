using System.Collections.Concurrent;
using System.Text.Json;
using CodeControl.Core.Calculations;
using CodeControl.Core.Devices;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Runtime.Drivers;
using CodeControl.Runtime.Engine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodeControl.Runtime.Calculated;

/// <summary>
/// Estado de contadores e horímetros por variável calculada, salvo em arquivo JSON a cada minuto e ao parar,
/// para o horímetro não zerar quando o serviço reinicia. Gravação atômica (arquivo temporário + troca).
/// </summary>
public sealed partial class CalculationStateStore(RuntimeOptions options, ILogger<CalculationStateStore> logger)
{
    private readonly ConcurrentDictionary<Guid, CalculationState> _states = new();
    private readonly Lock _gate = new();
    private bool _loaded;
    private DateTimeOffset _lastSave = DateTimeOffset.MinValue;

    public CalculationState For(Guid variableId)
    {
        EnsureLoaded();
        return _states.GetOrAdd(variableId, _ => new CalculationState());
    }

    public void SaveIfDue(DateTimeOffset now)
    {
        if (now - _lastSave >= TimeSpan.FromMinutes(1))
        {
            Save(now);
        }
    }

    public void Save(DateTimeOffset now)
    {
        if (options.CalculationStateFile is not { } file)
        {
            return;
        }

        lock (_gate)
        {
            _lastSave = now;
            try
            {
                var data = _states.ToDictionary(kv => kv.Key, kv => kv.Value.Values.ToDictionary(v => v.Key, v => v.Value));
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
                var temp = file + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(data));
                File.Move(temp, file, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogSaveFailed(logger, ex, file);
            }
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        lock (_gate)
        {
            if (_loaded)
            {
                return;
            }

            _loaded = true;
            if (options.CalculationStateFile is not { } file || !File.Exists(file))
            {
                return;
            }

            try
            {
                var data = JsonSerializer.Deserialize<Dictionary<Guid, Dictionary<string, double>>>(File.ReadAllText(file)) ?? [];
                foreach (var (id, values) in data)
                {
                    _states[id] = new CalculationState(values);
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // Não apaga o arquivo: fica para análise; os contadores recomeçam e o log explica.
                LogLoadFailed(logger, ex, file);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Não foi possível salvar o estado das variáveis calculadas em {File}.")]
    private static partial void LogSaveFailed(ILogger logger, Exception ex, string file);

    [LoggerMessage(Level = LogLevel.Error, Message = "Estado das variáveis calculadas ilegível em {File}: contadores e horímetros recomeçam do zero.")]
    private static partial void LogLoadFailed(ILogger logger, Exception ex, string file);
}

public sealed class CalculatedDriverProvider(IServiceProvider services) : IProtocolDriverProvider
{
    public ProtocolType Protocol => ProtocolType.Calculated;

    public IProtocolDriver Create(Device device) =>
        new CalculatedDriver(services.GetRequiredService<AcquisitionEngine>(), services.GetRequiredService<CalculationStateStore>(), services.GetService<TimeProvider>() ?? TimeProvider.System);
}

/// <summary>
/// "Driver" das variáveis calculadas: em vez de falar com um equipamento, avalia a expressão de cada variável
/// (guardada no campo endereço) sobre os últimos valores do motor. As calculadas do mesmo dispositivo são
/// avaliadas em ordem de dependência, então uma pode usar o resultado da outra no mesmo ciclo.
/// </summary>
public sealed class CalculatedDriver(AcquisitionEngine engine, CalculationStateStore states, TimeProvider clock) : IProtocolDriver
{
    private readonly Dictionary<string, CalculatedExpression?> _parsed = new(StringComparer.Ordinal);

    public bool IsConnected { get; private set; }

    public Task ConnectAsync(CancellationToken ct)
    {
        IsConnected = true;
        return Task.CompletedTask;
    }

    public Task DisconnectAsync(CancellationToken ct)
    {
        IsConnected = false;
        states.Save(clock.GetUtcNow());
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<DriverReadResult>> ReadAsync(IReadOnlyList<Variable> variables, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(variables);
        var now = clock.GetUtcNow();
        var configured = engine.ConfiguredVariables;
        var references = new CalculatedReferences(configured.Select(c => new ReferenceCandidate(c.Variable.Id, c.Device.Name, c.Variable.Name,
            c.Device.Protocol == ProtocolType.Calculated ? c.Variable.Address ?? string.Empty : null)));
        var snapshots = engine.GetVariableSnapshots().ToDictionary(s => s.VariableId);
        var fresh = new Dictionary<Guid, CalculationInput>();

        // Ordem de dependência dentro deste dispositivo.
        var byId = variables.ToDictionary(v => v.Id);
        var dependencies = variables.ToDictionary(
            v => v.Id,
            v => (IReadOnlyList<Guid>)(Parse(v.Address)?.References.Select(r => references.Resolve(r).Variable?.VariableId).OfType<Guid>().ToList() ?? []));
        var results = new List<DriverReadResult>(variables.Count);
        foreach (var id in CalculatedReferences.Order(dependencies))
        {
            var variable = byId[id];
            var expression = Parse(variable.Address);
            if (expression is null)
            {
                var error = CalculatedExpression.TryParse(variable.Address, out _, out var message) ? "Expressão inválida." : message;
                results.Add(DriverReadResult.Failed(id, "Expressão inválida: " + error));
                continue;
            }

            var context = new Context(now, states.For(id), name =>
            {
                var (target, error) = references.Resolve(name);
                if (target is null)
                {
                    return new CalculationInput(null, DataQuality.Bad);
                }

                if (target.VariableId == id)
                {
                    return new CalculationInput(null, DataQuality.Bad);
                }

                if (fresh.TryGetValue(target.VariableId, out var computed))
                {
                    return computed;
                }

                return snapshots.TryGetValue(target.VariableId, out var s) ? new CalculationInput(ToNumber(s.Value), s.Quality) : new CalculationInput(null, DataQuality.Bad);
            });
            var result = expression.Evaluate(context);
            if (result.Value is { } value)
            {
                var raw = variable.DataType == DataType.Boolean ? VariableValue.FromBoolean(Math.Abs(value) > 1e-9) : VariableValue.FromNumber(value);
                results.Add(new DriverReadResult(id, raw, result.Quality == DataQuality.Good ? DataQuality.Good : DataQuality.Uncertain, now, result.Message));
                fresh[id] = new CalculationInput(value, result.Quality);
            }
            else
            {
                results.Add(DriverReadResult.Failed(id, result.Message ?? "Sem resultado.", result.Quality == DataQuality.Disconnected ? DataQuality.Bad : result.Quality));
                fresh[id] = new CalculationInput(null, DataQuality.Bad);
            }
        }

        states.SaveIfDue(now);
        return Task.FromResult<IReadOnlyList<DriverReadResult>>(results);
    }

    public ValueTask DisposeAsync()
    {
        states.Save(clock.GetUtcNow());
        return ValueTask.CompletedTask;
    }

    private CalculatedExpression? Parse(string? text)
    {
        var key = text ?? string.Empty;
        if (!_parsed.TryGetValue(key, out var parsed))
        {
            _parsed[key] = CalculatedExpression.TryParse(text, out parsed, out _) ? parsed : null;
        }

        return parsed;
    }

    private static double? ToNumber(VariableValue value) => value.Kind switch
    {
        ValueKind.Number => value.Number,
        ValueKind.Boolean => value.Boolean ? 1 : 0,
        _ => null,
    };

    private sealed class Context(DateTimeOffset now, ICalculationState state, Func<string, CalculationInput> read) : ICalculationContext
    {
        public DateTimeOffset Now => now;

        public ICalculationState State => state;

        public CalculationInput Read(string reference) => read(reference);
    }
}
