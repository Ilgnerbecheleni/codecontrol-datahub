using System.Globalization;

namespace CodeControl.Storage.Repositories;

/// <summary>
/// Conversões entre tipos .NET e colunas SQLite. Guardamos GUIDs e datas como TEXT (ISO 8601),
/// legível em qualquer ferramenta de banco e independente de como cada driver trata esses tipos.
/// </summary>
internal static class Converters
{
    public static string ToDb(this Guid id) => id.ToString("D");

    public static string ToDb(this DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public static string? ToDb(this DateTimeOffset? value) => value?.ToDb();

    public static DateTimeOffset ToDateTimeOffset(this string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    public static DateTimeOffset? ToNullableDateTimeOffset(this string? value) =>
        value is null ? null : value.ToDateTimeOffset();

    public static TEnum ToEnum<TEnum>(this string value)
        where TEnum : struct, Enum =>
        Enum.Parse<TEnum>(value, ignoreCase: true);

    /// <summary>Chave usada nos índices únicos: comparar nomes sem diferenciar maiúsculas/minúsculas.</summary>
    public static string ToNormalizedKey(this string name) => name.Trim().ToUpperInvariant();
}
