using CodeControl.Core.Modbus;
using CodeControl.Core.Variables;

namespace CodeControl.Protocols.Modbus;

/// <summary>Uma variável já com o endereço interpretado.</summary>
public sealed record ModbusPoint(Variable Variable, ModbusAddress Address, int Count, ModbusByteOrder ByteOrder);

/// <summary>Uma requisição de leitura: área, primeiro endereço, quantidade e as variáveis atendidas.</summary>
public sealed record ModbusReadBlock(ModbusArea Area, ushort Start, ushort Count, IReadOnlyList<ModbusPoint> Points);

/// <summary>
/// Agrupa variáveis da mesma área em poucas requisições: endereços contíguos (ou com buracos de até
/// <c>maxGap</c>) entram no mesmo bloco, respeitando o limite de registradores por pedido.
/// Ex.: HR:0, HR:1, HR:2 (Float32 em HR:2-3) viram <b>uma</b> leitura de 4 registradores, em vez de três.
/// </summary>
public static class ModbusReadPlanner
{
    public static IReadOnlyList<ModbusReadBlock> Plan(IEnumerable<ModbusPoint> points, int maxRegisters, int maxGap)
    {
        ArgumentNullException.ThrowIfNull(points);
        var blocks = new List<ModbusReadBlock>();
        foreach (var area in points.GroupBy(p => p.Address.Area))
        {
            var isBits = area.Key is ModbusArea.Coil or ModbusArea.DiscreteInput;
            var limit = isBits ? ModbusDeviceSettings.MaxBitsPerRequestLimit : Math.Clamp(maxRegisters, 1, ModbusDeviceSettings.MaxRegistersPerRequestLimit);
            var gap = isBits ? maxGap * 16 : maxGap;

            var current = new List<ModbusPoint>();
            int start = 0, end = 0; // end = último endereço + 1
            foreach (var point in area.OrderBy(p => p.Address.Offset).ThenByDescending(p => p.Count))
            {
                var pointStart = (int)point.Address.Offset;
                var pointEnd = pointStart + point.Count;
                var fits = current.Count > 0
                           && pointStart - end <= gap
                           && Math.Max(end, pointEnd) - start <= limit;
                if (!fits && current.Count > 0)
                {
                    blocks.Add(new ModbusReadBlock(area.Key, (ushort)start, (ushort)(end - start), current));
                    current = [];
                }

                if (current.Count == 0)
                {
                    start = pointStart;
                    end = pointEnd;
                }
                else
                {
                    end = Math.Max(end, pointEnd);
                }

                current.Add(point);
            }

            if (current.Count > 0)
            {
                blocks.Add(new ModbusReadBlock(area.Key, (ushort)start, (ushort)(end - start), current));
            }
        }

        return blocks;
    }
}
