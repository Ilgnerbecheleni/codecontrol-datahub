using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Domain.Variables;

namespace CodeControl.DataHub.Infrastructure.Connectors.ModbusTcp;

public sealed record ModbusReadItem(VariableSnapshot Variable, ModbusFunction Function, int Address, int Count);

public sealed record ModbusReadBlock(ModbusFunction Function, int Start, int Count, IReadOnlyList<ModbusReadItem> Items);

/// <summary>
/// Agrupa variáveis próximas em blocos de leitura para fazer menos requisições.
/// Ex.: registradores 0, 1, 2 e 10 viram uma leitura de 0 a 11 em vez de quatro leituras.
/// </summary>
public static class ModbusReadPlanner
{
    /// <summary>Limites do protocolo por requisição.</summary>
    public const int MaxRegistersPerRead = 125;
    public const int MaxBitsPerRead = 2000;

    public static IReadOnlyList<ModbusReadBlock> Plan(IEnumerable<ModbusReadItem> items, int maxGap = 16)
    {
        var blocks = new List<ModbusReadBlock>();
        foreach (var group in items.GroupBy(i => i.Function))
        {
            var max = group.Key.IsBitFunction() ? MaxBitsPerRead : MaxRegistersPerRead;
            var current = new List<ModbusReadItem>();
            int start = 0, end = 0; // end exclusivo

            foreach (var item in group.OrderBy(i => i.Address))
            {
                var itemEnd = item.Address + item.Count;
                var fits = current.Count > 0
                    && item.Address - end <= maxGap
                    && Math.Max(end, itemEnd) - start <= max;

                if (!fits && current.Count > 0)
                {
                    blocks.Add(new ModbusReadBlock(group.Key, start, end - start, current));
                    current = [];
                }

                if (current.Count == 0)
                {
                    start = item.Address;
                    end = itemEnd;
                }

                current.Add(item);
                end = Math.Max(end, itemEnd);
            }

            if (current.Count > 0)
            {
                blocks.Add(new ModbusReadBlock(group.Key, start, end - start, current));
            }
        }

        return blocks;
    }
}
