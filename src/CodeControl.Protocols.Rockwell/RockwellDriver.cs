using System.Buffers.Binary;
using System.Net.Sockets;
using ProtocolType = CodeControl.Core.Devices.ProtocolType;
using CodeControl.Contracts;
using CodeControl.Core.Devices;
using CodeControl.Core.Rockwell;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CodeControl.Runtime.Drivers;
using libplctag;
using Microsoft.Extensions.Logging;

namespace CodeControl.Protocols.Rockwell;

public sealed class RockwellDriverProvider : IProtocolDriverProvider
{
    private readonly TimeProvider _clock;
    private readonly ILoggerFactory _loggers;

    public RockwellDriverProvider(TimeProvider clock, ILoggerFactory loggers)
    {
        _clock = clock;
        _loggers = loggers;

        // Por padrão a libplctag.NET regrava a biblioteca nativa (plctag.dll / libplctag.so) na pasta do programa a
        // cada execução, o que falha em "Arquivos de Programas" sem permissão de escrita. O pacote já traz o arquivo;
        // só é extraído se estiver faltando (ex.: compilação de desenvolvimento).
        DisableForcedExtraction();
    }

    public ProtocolType Protocol => ProtocolType.EtherNetIp;

    private static readonly Lock ExtractionGate = new();
    private static bool _extractionConfigured;

    /// <summary>
    /// Só pode ser chamado antes da primeira tag: depois que a biblioteca nativa carrega, a libplctag.NET recusa a
    /// troca (InvalidOperationException). Feito uma vez por processo, com vários providers (ex.: testes).
    /// </summary>
    private static void DisableForcedExtraction()
    {
        lock (ExtractionGate)
        {
            if (_extractionConfigured)
            {
                return;
            }

            _extractionConfigured = true;
            try
            {
                libplctag.NativeImport.plctag.ForceExtractLibrary = false;
            }
            catch (InvalidOperationException)
            {
                // Biblioteca já carregada por outra parte do processo: a configuração não importa mais.
            }
        }
    }

    public IProtocolDriver Create(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var settings = RockwellDeviceSettings.Read(device.ConnectionSettingsJson);
        return new RockwellDriver(device, settings, new LibPlcTagFactory(), _clock, _loggers.CreateLogger<RockwellDriver>());
    }
}

/// <summary>
/// Driver EtherNet/IP para CLPs Logix e Micro800. Cada variável é uma tag da libplctag, aberta uma vez e
/// reaproveitada; as leituras de um ciclo saem juntas (a libplctag agrupa os pedidos no mesmo pacote CIP).
/// Tag inexistente ou de tipo incompatível = variável BAD. Se nenhuma tag responde por falha de rede,
/// é perda de comunicação (exceção para o motor reconectar).
/// </summary>
public sealed partial class RockwellDriver : IProtocolDriver, ITrafficReporter
{
    private readonly Device _device;
    private readonly RockwellDeviceSettings _settings;
    private readonly ILogixTagFactory _factory;
    private readonly TimeProvider _clock;
    private readonly ILogger<RockwellDriver> _logger;
    private readonly Dictionary<Guid, OpenTag> _tags = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _requests;
    private long _responses;
    private long _timeouts;
    private long _exceptions;
    private string? _lastException;
    private bool _connected;

    internal RockwellDriver(Device device, RockwellDeviceSettings settings, ILogixTagFactory factory, TimeProvider clock, ILogger<RockwellDriver> logger)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _factory = factory;
        _clock = clock;
        _logger = logger;
    }

    public bool IsConnected => _connected;

    /// <summary>Cada tag recebe o timeout do dispositivo; um ciclo pode abrir várias.</summary>
    public bool HandlesRequestTimeouts => true;

    /// <summary>Teste de conexão sem TCP real (testes de unidade).</summary>
    internal Func<CancellationToken, Task>? ConnectProbe { get; init; }

    public DeviceTraffic Traffic => new(
        Interlocked.Read(ref _requests),
        Interlocked.Read(ref _responses),
        Interlocked.Read(ref _timeouts),
        Interlocked.Read(ref _exceptions),
        0,
        0,
        Volatile.Read(ref _lastException));

    private TimeSpan Timeout => TimeSpan.FromMilliseconds(_device.TimeoutMs);

    /// <summary>
    /// A libplctag abre a sessão EtherNet/IP sob demanda. Aqui só confirmamos que o CLP aceita TCP na porta,
    /// para a falha "equipamento desligado / IP errado" aparecer logo, com mensagem clara.
    /// </summary>
    public async Task ConnectAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            if (ConnectProbe is not null)
            {
                await ConnectProbe(timeout.Token).ConfigureAwait(false);
            }
            else
            {
                using var client = new TcpClient();
                await client.ConnectAsync(_settings.Host, _settings.Port, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Interlocked.Increment(ref _timeouts);
            throw new TimeoutException($"O CLP {_settings.Host}:{_settings.Port} não respondeu em {_device.TimeoutMs} ms.");
        }
        catch (SocketException ex)
        {
            throw new IOException($"Não foi possível conectar ao CLP {_settings.Host}:{_settings.Port}: {ex.Message}", ex);
        }

        _connected = true;
    }

    public async Task DisconnectAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            CloseTags();
            _connected = false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<DriverReadResult>> ReadAsync(IReadOnlyList<Variable> variables, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(variables);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var results = new DriverReadResult[variables.Count];
            var pending = new List<Task>(variables.Count);
            var communicationFailures = 0;
            var attempted = 0;
            for (var i = 0; i < variables.Count; i++)
            {
                var variable = variables[i];
                if (!RockwellTagAddress.TryParse(variable.Address, out var address, out var error))
                {
                    results[i] = DriverReadResult.Failed(variable.Id, error);
                    continue;
                }

                attempted++;
                var index = i;
                pending.Add(ReadOneAsync(variable, address, ct).ContinueWith(
                    t =>
                    {
                        if (t.IsCompletedSuccessfully)
                        {
                            results[index] = t.Result;
                            return;
                        }

                        var ex = t.Exception?.GetBaseException() ?? new OperationCanceledException();
                        if (IsCommunicationFailure(ex))
                        {
                            Interlocked.Increment(ref communicationFailures);
                        }

                        results[index] = DriverReadResult.Failed(variable.Id, Describe(ex, address.TagName));
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default));
            }

            await Task.WhenAll(pending).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (attempted > 0 && communicationFailures == attempted)
            {
                // Nada respondeu por falha de rede: o motor marca o dispositivo como sem comunicação e reconecta.
                _connected = false;
                CloseTags();
                throw new IOException(results.First(r => r?.Error is not null).Error);
            }

            return results;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task WriteAsync(Variable variable, VariableValue rawValue, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(variable);
        if (!RockwellTagAddress.TryParse(variable.Address, out var address, out var error))
        {
            throw new ArgumentException(error, nameof(variable));
        }

        if (address.Bit is not null)
        {
            throw new NotSupportedException("Escrita em bit de inteiro não é suportada. Use uma tag BOOL.");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var tag = await OpenAsync(variable, address, ct).ConfigureAwait(false);
            if (variable.DataType == DataType.String)
            {
                tag.Tag.SetString(rawValue.Text ?? string.Empty);
            }
            else
            {
                var current = tag.Tag.GetBuffer();
                tag.Tag.SetBuffer(LogixCodec.Encode(variable.DataType, rawValue, current.Length));
            }

            Interlocked.Increment(ref _requests);
            try
            {
                await tag.Tag.WriteAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is LibPlcTagException)
            {
                Fail(ex);
                throw new IOException(Describe(ex, address.TagName), ex);
            }

            Interlocked.Increment(ref _responses);
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        CloseTags();
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<DriverReadResult> ReadOneAsync(Variable variable, RockwellTagAddress address, CancellationToken ct)
    {
        var tag = await OpenAsync(variable, address, ct).ConfigureAwait(false);
        Interlocked.Increment(ref _requests);
        try
        {
            await tag.Tag.ReadAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is LibPlcTagException)
        {
            Fail(ex);
            throw;
        }

        Interlocked.Increment(ref _responses);
        var now = _clock.GetUtcNow();
        if (variable.DataType == DataType.String)
        {
            return new DriverReadResult(variable.Id, VariableValue.FromText(tag.Tag.GetString()), DataQuality.Good, now);
        }

        var buffer = tag.Tag.GetBuffer();
        if (!LogixCodec.TryDecode(variable.DataType, address.Bit, buffer, out var value, out var error))
        {
            return DriverReadResult.Failed(variable.Id, $"Tag '{address.TagName}': {error}");
        }

        return new DriverReadResult(variable.Id, value, DataQuality.Good, now);
    }

    private async Task<OpenTag> OpenAsync(Variable variable, RockwellTagAddress address, CancellationToken ct)
    {
        lock (_tags)
        {
            if (_tags.TryGetValue(variable.Id, out var existing) && existing.TagName == address.TagName)
            {
                return existing;
            }
        }

        var tag = _factory.Create(_settings, address.TagName, Timeout);
        Interlocked.Increment(ref _requests);
        try
        {
            await tag.InitializeAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            tag.Dispose();
            if (ex is LibPlcTagException)
            {
                Fail(ex);
            }

            throw;
        }

        Interlocked.Increment(ref _responses);
        var open = new OpenTag(address.TagName, tag);
        lock (_tags)
        {
            if (_tags.Remove(variable.Id, out var previous))
            {
                previous.Tag.Dispose();
            }

            _tags[variable.Id] = open;
        }

        LogTagOpened(_logger, _device.Name, address.TagName);
        return open;
    }

    private void Fail(Exception ex)
    {
        if (ex.Message == nameof(Status.ErrorTimeout))
        {
            Interlocked.Increment(ref _timeouts);
        }
        else
        {
            Interlocked.Increment(ref _exceptions);
        }

        Volatile.Write(ref _lastException, StatusText(ex.Message));
    }

    private void CloseTags()
    {
        lock (_tags)
        {
            foreach (var tag in _tags.Values)
            {
                tag.Tag.Dispose();
            }

            _tags.Clear();
        }
    }

    /// <summary>Falhas de rede (CLP fora do ar, cabo, IP errado) contra falhas da tag (nome, tipo, permissão).</summary>
    internal static bool IsCommunicationFailure(Exception ex) => ex switch
    {
        LibPlcTagException plc => plc.Message is nameof(Status.ErrorTimeout) or nameof(Status.ErrorBadConnection) or nameof(Status.ErrorBadGateway)
            or nameof(Status.ErrorOpen) or nameof(Status.ErrorWinsock) or nameof(Status.ErrorRead) or nameof(Status.ErrorWrite) or nameof(Status.ErrorClose),
        TimeoutException or IOException or SocketException => true,
        _ => false,
    };

    private static string Describe(Exception ex, string tagName) => ex switch
    {
        LibPlcTagException plc => $"Tag '{tagName}': {StatusText(plc.Message)}",
        OperationCanceledException => $"Tag '{tagName}': leitura cancelada.",
        _ => $"Tag '{tagName}': {ex.Message}",
    };

    /// <summary>Mensagens da libplctag em português, com o código original entre parênteses para suporte.</summary>
    internal static string StatusText(string status) => status switch
    {
        nameof(Status.ErrorTimeout) => "o CLP não respondeu no tempo limite (ErrorTimeout).",
        nameof(Status.ErrorNotFound) => "tag não encontrada no CLP; confira o nome e se é global ou de programa (ErrorNotFound).",
        nameof(Status.ErrorBadParam) => "nome de tag ou caminho não aceito pelo CLP; confira o nome, o caminho e a família (ErrorBadParam).",
        nameof(Status.ErrorNotAllowed) => "o CLP recusou o acesso à tag; verifique se ela é externa/acessível (ErrorNotAllowed).",
        nameof(Status.ErrorBadConnection) or nameof(Status.ErrorBadGateway) or nameof(Status.ErrorOpen) or nameof(Status.ErrorWinsock)
            => $"falha de conexão com o CLP ({status}).",
        nameof(Status.ErrorBadData) or nameof(Status.ErrorBadReply) => $"resposta inválida do CLP ({status}).",
        nameof(Status.ErrorTooSmall) or nameof(Status.ErrorTooLarge) or nameof(Status.ErrorOutOfBounds)
            => $"o tamanho da tag não corresponde ao tipo cadastrado ({status}).",
        nameof(Status.ErrorUnsupported) or nameof(Status.ErrorNotImplemented) => $"operação não suportada por este CLP ({status}).",
        nameof(Status.ErrorRemoteErr) => "o CLP devolveu erro para o pedido (ErrorRemoteErr).",
        _ => $"erro da libplctag ({status}).",
    };

    private sealed record OpenTag(string TagName, ILogixTag Tag);

    [LoggerMessage(Level = LogLevel.Debug, Message = "EtherNet/IP '{DeviceName}': tag {TagName} aberta.")]
    private static partial void LogTagOpened(ILogger logger, string deviceName, string tagName);
}

/// <summary>Conversão dos bytes de uma tag Logix (little-endian) para os tipos do DataHub, e de volta.</summary>
internal static class LogixCodec
{
    public static bool TryDecode(DataType type, int? bit, byte[] data, out VariableValue value, out string error)
    {
        value = VariableValue.None;
        error = string.Empty;
        var span = data.AsSpan();
        if (bit is { } b)
        {
            if (span.Length is not (1 or 2 or 4 or 8) || b >= span.Length * 8)
            {
                error = $"o bit {b} não existe numa tag de {span.Length} byte(s).";
                return false;
            }

            var raw = span.Length switch
            {
                1 => span[0],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(span),
                4 => BinaryPrimitives.ReadUInt32LittleEndian(span),
                _ => BinaryPrimitives.ReadUInt64LittleEndian(span),
            };
            value = VariableValue.FromBoolean(((raw >> b) & 1) == 1);
            return true;
        }

        var needed = Size(type);
        if (span.Length < needed)
        {
            error = $"a tag tem {span.Length} byte(s), menos que os {needed} do tipo {RockwellTagAddress.LogixType(type)}. Confira o tipo da variável.";
            return false;
        }

        value = type switch
        {
            // BOOL no Logix ocupa 1 byte (0 ou 1); um BOOL de matriz chega empacotado em DWORD (bit 0 do primeiro byte).
            DataType.Boolean => VariableValue.FromBoolean((span[0] & 1) == 1),
            DataType.Byte => VariableValue.FromNumber(span[0]),
            DataType.Int16 => VariableValue.FromNumber(BinaryPrimitives.ReadInt16LittleEndian(span)),
            DataType.UInt16 => VariableValue.FromNumber(BinaryPrimitives.ReadUInt16LittleEndian(span)),
            DataType.Int32 => VariableValue.FromNumber(BinaryPrimitives.ReadInt32LittleEndian(span)),
            DataType.UInt32 => VariableValue.FromNumber(BinaryPrimitives.ReadUInt32LittleEndian(span)),
            DataType.Int64 => VariableValue.FromNumber(BinaryPrimitives.ReadInt64LittleEndian(span)),
            DataType.UInt64 => VariableValue.FromNumber(BinaryPrimitives.ReadUInt64LittleEndian(span)),
            DataType.Float32 => VariableValue.FromNumber(BinaryPrimitives.ReadSingleLittleEndian(span)),
            DataType.Float64 => VariableValue.FromNumber(BinaryPrimitives.ReadDoubleLittleEndian(span)),
            _ => VariableValue.None,
        };
        if (!value.HasValue)
        {
            error = $"tipo {type} não suportado em EtherNet/IP.";
            return false;
        }

        return true;
    }

    /// <summary>Monta o buffer de escrita. Mantém o tamanho da tag (ex.: BOOL de 1 byte).</summary>
    public static byte[] Encode(DataType type, VariableValue value, int tagSize)
    {
        var number = value.AsDouble() ?? throw new ArgumentException("Valor numérico ou booleano esperado.", nameof(value));
        var needed = Size(type);
        if (tagSize < needed)
        {
            throw new InvalidOperationException($"A tag tem {tagSize} byte(s), menos que os {needed} do tipo {RockwellTagAddress.LogixType(type)}.");
        }

        var data = new byte[tagSize];
        var span = data.AsSpan();
        switch (type)
        {
            case DataType.Boolean: span[0] = number != 0 ? (byte)1 : (byte)0; break;
            case DataType.Byte: span[0] = checked((byte)number); break;
            case DataType.Int16: BinaryPrimitives.WriteInt16LittleEndian(span, checked((short)number)); break;
            case DataType.UInt16: BinaryPrimitives.WriteUInt16LittleEndian(span, checked((ushort)number)); break;
            case DataType.Int32: BinaryPrimitives.WriteInt32LittleEndian(span, checked((int)number)); break;
            case DataType.UInt32: BinaryPrimitives.WriteUInt32LittleEndian(span, checked((uint)number)); break;
            case DataType.Int64: BinaryPrimitives.WriteInt64LittleEndian(span, checked((long)number)); break;
            case DataType.UInt64: BinaryPrimitives.WriteUInt64LittleEndian(span, checked((ulong)number)); break;
            case DataType.Float32: BinaryPrimitives.WriteSingleLittleEndian(span, (float)number); break;
            case DataType.Float64: BinaryPrimitives.WriteDoubleLittleEndian(span, number); break;
            default: throw new NotSupportedException($"Escrita do tipo {type} não suportada em EtherNet/IP.");
        }

        return data;
    }

    public static int Size(DataType type) => type switch
    {
        DataType.Boolean or DataType.Byte => 1,
        DataType.Int16 or DataType.UInt16 => 2,
        DataType.Int32 or DataType.UInt32 or DataType.Float32 => 4,
        DataType.Int64 or DataType.UInt64 or DataType.Float64 => 8,
        _ => 0,
    };
}
