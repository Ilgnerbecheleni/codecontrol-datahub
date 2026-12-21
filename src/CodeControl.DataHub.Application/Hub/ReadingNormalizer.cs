using System.Globalization;
using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Domain.Readings;
using CodeControl.DataHub.Domain.Variables;

namespace CodeControl.DataHub.Application.Hub;

/// <summary>
/// Converte a leitura bruta do conector no tipo declarado da variável e aplica a escala.
/// Valor incompatível com o tipo (ex.: texto "abc" numa Float32, 70000 numa Int16) vira Bad,
/// nunca exceção. Leituras que já chegam com qualidade ruim passam sem valor.
/// </summary>
public static class ReadingNormalizer
{
    public static Reading Normalize(DeviceSnapshot device, VariableSnapshot variable, RawReading raw, DateTimeOffset receivedAt)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(variable);
        ArgumentNullException.ThrowIfNull(raw);

        if (raw.Quality != Quality.Good)
        {
            return new Reading(device.Id, variable.Id, ReadingValue.None, raw.Quality, receivedAt, raw.SourceTimestamp);
        }

        var value = Convert(raw.Value, variable);
        return value is { } v
            ? new Reading(device.Id, variable.Id, v, Quality.Good, receivedAt, raw.SourceTimestamp)
            : new Reading(device.Id, variable.Id, ReadingValue.None, Quality.Bad, receivedAt, raw.SourceTimestamp);
    }

    private static ReadingValue? Convert(ReadingValue raw, VariableSnapshot variable) => variable.DataType switch
    {
        DataType.Bool => ToBool(raw) is { } b ? ReadingValue.FromBool(b) : null,
        DataType.String => raw.Kind == ValueKind.None ? null : ReadingValue.FromText(raw.ToString()),
        DataType.Float32 => ToNumber(raw) is { } f && float.IsFinite((float)f)
            ? ReadingValue.FromNumber(variable.Scaling.Apply((float)f))
            : null,
        DataType.Int16 => Integer(raw, short.MinValue, short.MaxValue, variable.Scaling),
        DataType.UInt16 => Integer(raw, ushort.MinValue, ushort.MaxValue, variable.Scaling),
        DataType.Int32 => Integer(raw, int.MinValue, int.MaxValue, variable.Scaling),
        _ => null,
    };

    private static ReadingValue? Integer(ReadingValue raw, double min, double max, Scaling scaling) =>
        ToNumber(raw) is { } n && n == Math.Floor(n) && n >= min && n <= max
            ? ReadingValue.FromNumber(scaling.Apply(n))
            : null;

    private static double? ToNumber(ReadingValue raw) => raw.Kind switch
    {
        ValueKind.Number when double.IsFinite(raw.Number!.Value) => raw.Number,
        ValueKind.Bool => raw.Bool!.Value ? 1 : 0,
        ValueKind.Text when double.TryParse(raw.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
            && double.IsFinite(n) => n,
        _ => null,
    };

    private static bool? ToBool(ReadingValue raw) => raw.Kind switch
    {
        ValueKind.Bool => raw.Bool,
        ValueKind.Number => raw.Number != 0,
        ValueKind.Text => raw.Text!.Trim().ToUpperInvariant() switch
        {
            "TRUE" or "1" or "ON" => true,
            "FALSE" or "0" or "OFF" => false,
            _ => null,
        },
        _ => null,
    };
}
