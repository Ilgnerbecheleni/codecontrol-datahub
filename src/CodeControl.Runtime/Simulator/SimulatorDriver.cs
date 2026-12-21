using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using CodeControl.Core.Devices;
using CodeControl.Core.Simulation;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Runtime.Drivers;

namespace CodeControl.Runtime.Simulator;

public sealed class SimulatorDriverProvider(TimeProvider clock) : IProtocolDriverProvider
{
    public ProtocolType Protocol => ProtocolType.Simulator;

    public IProtocolDriver Create(Device device) => new SimulatorDriver(SimulatorDriver.ReadSettings(device), clock, Random.Shared);
}

/// <summary>
/// Driver do simulador interno. Gera valores brutos conforme o sinal configurado em cada variável
/// e pode simular falhas de leitura (por variável) e de comunicação (por dispositivo).
/// Os dados gerados são sempre identificados como vindos do "Simulador interno".
/// </summary>
public sealed class SimulatorDriver(SimulatorDeviceSettings settings, TimeProvider clock, Random random) : IProtocolDriver
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly SimulatorSignalSettings DefaultSignal = new();

    private readonly ConcurrentDictionary<Guid, long> _sequences = new();
    private DateTimeOffset _startedAt;

    public bool IsConnected { get; private set; }

    public static SimulatorDeviceSettings ReadSettings(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (string.IsNullOrWhiteSpace(device.ConnectionSettingsJson))
        {
            return new SimulatorDeviceSettings();
        }

        return JsonSerializer.Deserialize<SimulatorDeviceSettings>(device.ConnectionSettingsJson, Json) ?? new SimulatorDeviceSettings();
    }

    public static string WriteSettings(SimulatorDeviceSettings settings) => JsonSerializer.Serialize(settings, Json);

    public Task ConnectAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _startedAt = clock.GetUtcNow();
        IsConnected = true;
        return Task.CompletedTask;
    }

    public Task DisconnectAsync(CancellationToken ct)
    {
        IsConnected = false;
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<DriverReadResult>> ReadAsync(IReadOnlyList<Variable> variables, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(variables);
        if (!IsConnected)
        {
            throw new InvalidOperationException("Simulador desconectado.");
        }

        if (settings.ResponseDelayMs > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(settings.ResponseDelayMs), clock, ct).ConfigureAwait(false);
        }

        if (Chance(settings.CommunicationFailureRatePercent))
        {
            IsConnected = false;
            throw new IOException("Falha de comunicação simulada.");
        }

        var now = clock.GetUtcNow();
        var elapsed = (now - _startedAt).TotalSeconds;
        var results = new List<DriverReadResult>(variables.Count);
        foreach (var variable in variables)
        {
            var signal = variable.Simulation ?? DefaultSignal;
            if (Chance(signal.FailureRatePercent))
            {
                results.Add(DriverReadResult.Failed(variable.Id, "Falha de leitura simulada."));
                continue;
            }

            var sequence = _sequences.AddOrUpdate(variable.Id, 0, (_, s) => s + 1);
            var raw = SignalGenerator.Generate(signal, elapsed, sequence, random);
            results.Add(new DriverReadResult(variable.Id, ToRaw(variable.DataType, raw, sequence, now), DataQuality.Good, now));
        }

        return results;
    }

    public ValueTask DisposeAsync()
    {
        IsConnected = false;
        return ValueTask.CompletedTask;
    }

    private static VariableValue ToRaw(DataType type, double raw, long sequence, DateTimeOffset now) => type switch
    {
        DataType.Boolean => VariableValue.FromBoolean(raw > 0.5),
        DataType.String => VariableValue.FromText(string.Create(CultureInfo.InvariantCulture, $"SIM-{sequence:D6}")),
        DataType.DateTime => VariableValue.FromDateTime(now),
        _ => VariableValue.FromNumber(raw),
    };

    private bool Chance(double percent) => percent > 0 && random.NextDouble() * 100 < percent;
}
