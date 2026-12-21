using System.Threading.Channels;
using CodeControl.DataHub.Domain.Readings;

namespace CodeControl.DataHub.Application.Abstractions;

/// <summary>
/// Barramento interno pub/sub. Cada assinante recebe sua própria fila (fan-out),
/// então um consumidor lento não atrasa os outros.
/// </summary>
public interface IReadingBus
{
    void Publish(Reading reading);

    /// <summary>Cria uma assinatura nomeada. O nome aparece em logs e métricas de descarte.</summary>
    ChannelReader<Reading> Subscribe(string consumerName);
}
