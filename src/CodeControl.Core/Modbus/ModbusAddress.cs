using System.Globalization;
using System.Text.RegularExpressions;
using CodeControl.Core.Common;
using CodeControl.Core.Variables;

namespace CodeControl.Core.Modbus;

/// <summary>Área de memória Modbus (cada uma tem sua função de leitura).</summary>
public enum ModbusArea
{
    /// <summary>Bobinas: bits de leitura e escrita (função 01; escrita 05/15).</summary>
    Coil,

    /// <summary>Entradas discretas: bits somente leitura (função 02).</summary>
    DiscreteInput,

    /// <summary>Registradores de retenção: 16 bits de leitura e escrita (função 03; escrita 06/16).</summary>
    HoldingRegister,

    /// <summary>Registradores de entrada: 16 bits somente leitura (função 04).</summary>
    InputRegister,
}

/// <summary>
/// Ordem dos bytes de valores com mais de um registrador. As letras descrevem os bytes do valor,
/// do mais significativo (A) ao menos significativo, na ordem em que chegam do equipamento.
/// </summary>
public enum ModbusByteOrder
{
    /// <summary>ABCD — padrão Modbus (big-endian).</summary>
    ABCD,

    /// <summary>CDAB — palavras invertidas (comum em CLPs e medidores).</summary>
    CDAB,

    /// <summary>BADC — bytes invertidos dentro de cada registrador.</summary>
    BADC,

    /// <summary>DCBA — little-endian completo.</summary>
    DCBA,
}

/// <summary>
/// Endereço de uma variável Modbus, guardado como texto em <c>Variable.Address</c>.
/// <para>Formatos aceitos (sem diferenciar maiúsculas):</para>
/// <list type="bullet">
/// <item><c>HR:100</c>, <c>IR:0</c>, <c>CO:12</c>, <c>DI:3</c> — área + offset começando em 0 (como no protocolo).</item>
/// <item><c>40101</c>, <c>300001</c>, <c>00013</c>, <c>10004</c> — numeração Modicon (começa em 1).</item>
/// <item>Sufixos: <c>.3</c> bit de um registrador (0 a 15), <c>#10</c> quantidade de registradores de um texto,
/// <c>@CDAB</c> ordem de bytes própria da variável.</item>
/// </list>
/// </summary>
public sealed partial record ModbusAddress(ModbusArea Area, ushort Offset, int? Bit = null, int? Length = null, ModbusByteOrder? ByteOrder = null)
{
    public const int MaxStringRegisters = 125;

    public bool IsBitArea => Area is ModbusArea.Coil or ModbusArea.DiscreteInput;

    public bool IsWritableArea => Area is ModbusArea.Coil or ModbusArea.HoldingRegister;

    /// <summary>Forma canônica (ex.: <c>HR:100.3</c>), usada nas telas.</summary>
    public override string ToString()
    {
        var text = string.Create(CultureInfo.InvariantCulture, $"{Prefix(Area)}:{Offset}");
        if (Bit is { } bit)
        {
            text += string.Create(CultureInfo.InvariantCulture, $".{bit}");
        }

        if (Length is { } length)
        {
            text += string.Create(CultureInfo.InvariantCulture, $"#{length}");
        }

        return ByteOrder is { } order ? $"{text}@{order}" : text;
    }

    /// <summary>Descrição em português para a pré-visualização do editor.</summary>
    public string Describe(DataType type)
    {
        var area = Area switch
        {
            ModbusArea.Coil => "bobina (função 01)",
            ModbusArea.DiscreteInput => "entrada discreta (função 02)",
            ModbusArea.HoldingRegister => "registrador de retenção (função 03)",
            _ => "registrador de entrada (função 04)",
        };
        var count = RegisterCount(type);
        var span = IsBitArea ? $"bit {Offset}" : count == 1 ? $"registrador {Offset}" : $"registradores {Offset} a {Offset + count - 1}";
        var extra = Bit is { } bit ? $", bit {bit}" : string.Empty;
        return $"{area}, {span}{extra} · Modicon {ModiconNumber()}";
    }

    /// <summary>Número Modicon de 6 dígitos equivalente (ex.: HR:0 → 400001).</summary>
    public string ModiconNumber()
    {
        var digit = Area switch
        {
            ModbusArea.Coil => 0,
            ModbusArea.DiscreteInput => 1,
            ModbusArea.InputRegister => 3,
            _ => 4,
        };
        return string.Create(CultureInfo.InvariantCulture, $"{digit}{Offset + 1:D5}");
    }

    /// <summary>Quantidade de bits (áreas de bit) ou registradores que a variável ocupa.</summary>
    public int RegisterCount(DataType type)
    {
        if (IsBitArea || Bit is not null)
        {
            return 1;
        }

        return type switch
        {
            DataType.Int32 or DataType.UInt32 or DataType.Float32 => 2,
            DataType.Int64 or DataType.UInt64 or DataType.Float64 => 4,
            DataType.String => Length ?? 1,
            _ => 1,
        };
    }

    public static bool TryParse(string? text, out ModbusAddress address, out string error)
    {
        address = null!;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Informe o endereço Modbus (ex.: HR:100 ou 40101).";
            return false;
        }

        var match = AddressPattern().Match(text.Trim());
        if (!match.Success)
        {
            error = $"Endereço Modbus inválido: \"{text.Trim()}\". Use, por exemplo, HR:100, IR:0, CO:5, DI:2 ou 40101.";
            return false;
        }

        ModbusArea area;
        long offset;
        if (match.Groups["prefix"].Success)
        {
            area = match.Groups["prefix"].Value.ToUpperInvariant() switch
            {
                "HR" => ModbusArea.HoldingRegister,
                "IR" => ModbusArea.InputRegister,
                "CO" => ModbusArea.Coil,
                _ => ModbusArea.DiscreteInput,
            };
            offset = long.Parse(match.Groups["offset"].Value, CultureInfo.InvariantCulture);
        }
        else
        {
            var modicon = match.Groups["modicon"].Value;
            area = modicon[0] switch
            {
                '0' => ModbusArea.Coil,
                '1' => ModbusArea.DiscreteInput,
                '3' => ModbusArea.InputRegister,
                _ => ModbusArea.HoldingRegister,
            };
            var number = long.Parse(modicon[1..], CultureInfo.InvariantCulture);
            if (number < 1)
            {
                error = "Na numeração Modicon o endereço começa em 1 (ex.: 40001 é o primeiro registrador).";
                return false;
            }

            offset = number - 1;
        }

        if (offset > ushort.MaxValue)
        {
            error = "O endereço Modbus deve estar entre 0 e 65535.";
            return false;
        }

        int? bit = match.Groups["bit"].Success ? int.Parse(match.Groups["bit"].Value, CultureInfo.InvariantCulture) : null;
        int? length = match.Groups["length"].Success ? int.Parse(match.Groups["length"].Value, CultureInfo.InvariantCulture) : null;
        ModbusByteOrder? order = match.Groups["order"].Success ? Enum.Parse<ModbusByteOrder>(match.Groups["order"].Value, ignoreCase: true) : null;
        var isBitArea = area is ModbusArea.Coil or ModbusArea.DiscreteInput;

        if (bit is not null && (isBitArea || bit > 15))
        {
            error = isBitArea ? "Bobinas e entradas discretas já são bits: não use \".bit\"." : "O bit do registrador deve estar entre 0 e 15.";
            return false;
        }

        if (length is not null && (isBitArea || length is < 1 or > MaxStringRegisters))
        {
            error = isBitArea ? "\"#quantidade\" só vale para registradores." : $"A quantidade de registradores do texto deve estar entre 1 e {MaxStringRegisters}.";
            return false;
        }

        address = new ModbusAddress(area, (ushort)offset, bit, length, order);
        if (offset + address.RegisterCount(DataType.String) - 1 > ushort.MaxValue)
        {
            error = "O texto ultrapassa o último registrador (65535).";
            return false;
        }

        return true;
    }

    /// <summary>Regras que dependem do tipo de dado da variável.</summary>
    public IEnumerable<Error> ValidateFor(DataType type)
    {
        const string field = nameof(Variable.Address);
        if (IsBitArea && type != DataType.Boolean)
        {
            yield return Error.Validation(field, "Bobinas e entradas discretas só podem ser lidas como Booleano.");
        }

        if (Bit is not null && type != DataType.Boolean)
        {
            yield return Error.Validation(field, "Um bit de registrador (\".bit\") só pode ser lido como Booleano.");
        }

        if (type == DataType.String && Length is null && !IsBitArea)
        {
            yield return Error.Validation(field, "Para texto, informe quantos registradores ler com \"#\" (ex.: HR:200#10 lê 20 caracteres).");
        }

        if (type != DataType.String && Length is not null)
        {
            yield return Error.Validation(field, "\"#quantidade\" só vale para variáveis do tipo Texto.");
        }

        if (type == DataType.DateTime)
        {
            yield return Error.Validation(nameof(Variable.DataType), "Data/hora não é um tipo nativo do Modbus. Leia o valor como inteiro.");
        }

        if (Offset + RegisterCount(type) - 1 > ushort.MaxValue)
        {
            yield return Error.Validation(field, "A variável ultrapassa o último registrador (65535).");
        }
    }

    /// <summary>
    /// Monta o endereço a partir do formulário simplificado (etapa 10): área escolhida numa lista e só o número do
    /// registrador, como na tabela do fabricante (ex.: Holding + "7" → <c>HR:7</c>). Área nula = numeração Modicon
    /// (o número é usado como está, ex.: 40008). Um texto que já tem prefixo (HR:, IR:, CO:, DI:) vale como está.
    /// </summary>
    public static string Compose(ModbusArea? area, string? text)
    {
        var value = text?.Trim() ?? string.Empty;
        if (area is not { } chosen || value.Length == 0 || !char.IsAsciiDigit(value[0]))
        {
            return value;
        }

        return $"{Prefix(chosen)}:{value}";
    }

    /// <summary>
    /// O inverso de <see cref="Compose"/>, para abrir uma variável salva no formulário: <c>HR:7@CDAB</c> →
    /// (Holding, "7@CDAB"); <c>40008</c> → (null = Modicon, "40008"). Texto não reconhecido volta inteiro com Holding.
    /// </summary>
    public static (ModbusArea? Area, string Text) Split(string? address)
    {
        var value = address?.Trim() ?? string.Empty;
        var match = PrefixPattern().Match(value);
        if (match.Success)
        {
            var area = match.Groups["prefix"].Value.ToUpperInvariant() switch
            {
                "HR" => ModbusArea.HoldingRegister,
                "IR" => ModbusArea.InputRegister,
                "CO" => ModbusArea.Coil,
                _ => ModbusArea.DiscreteInput,
            };
            return (area, value[match.Length..]);
        }

        return value.Length > 0 && char.IsAsciiDigit(value[0]) && TryParse(value, out _, out _) ? (null, value) : (ModbusArea.HoldingRegister, value);
    }

    private static string Prefix(ModbusArea area) => area switch
    {
        ModbusArea.Coil => "CO",
        ModbusArea.DiscreteInput => "DI",
        ModbusArea.InputRegister => "IR",
        _ => "HR",
    };

    [GeneratedRegex(@"^(?:(?<prefix>HR|IR|CO|DI)\s*[:\s]?\s*(?<offset>\d{1,5})|(?<modicon>[0134]\d{4,5}))(?:\.(?<bit>\d{1,2}))?(?:#(?<length>\d{1,3}))?(?:@(?<order>ABCD|CDAB|BADC|DCBA))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AddressPattern();

    [GeneratedRegex(@"^(?<prefix>HR|IR|CO|DI)\s*[:\s]?\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PrefixPattern();
}
