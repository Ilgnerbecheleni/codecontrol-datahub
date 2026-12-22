using CodeControl.Core.Rockwell;
using libplctag;

namespace CodeControl.Protocols.Rockwell;

/// <summary>
/// Uma tag aberta no CLP. Abstração mínima sobre a <c>Tag</c> da libplctag para o driver poder ser testado
/// sem CLP (os testes de unidade usam uma implementação em memória).
/// </summary>
internal interface ILogixTag : IDisposable
{
    Task InitializeAsync(CancellationToken ct);

    Task ReadAsync(CancellationToken ct);

    Task WriteAsync(CancellationToken ct);

    /// <summary>Cópia dos bytes da tag (little-endian, como o CIP envia).</summary>
    byte[] GetBuffer();

    void SetBuffer(byte[] data);

    string GetString();

    void SetString(string value);
}

internal interface ILogixTagFactory
{
    ILogixTag Create(RockwellDeviceSettings settings, string tagName, TimeSpan timeout);
}

/// <summary>Tags reais, pela libplctag.</summary>
internal sealed class LibPlcTagFactory : ILogixTagFactory
{
    public ILogixTag Create(RockwellDeviceSettings settings, string tagName, TimeSpan timeout)
    {
        var tag = new Tag
        {
            Name = tagName,
            Gateway = settings.Port == RockwellDeviceSettings.DefaultPort ? settings.Host : $"{settings.Host}:{settings.Port}",
            Protocol = libplctag.Protocol.ab_eip,
            PlcType = settings.Family == RockwellPlcFamily.Micro800 ? PlcType.Micro800 : PlcType.ControlLogix,
            Timeout = timeout,
            UseConnectedMessaging = settings.UseConnectedMessaging,
        };
        if (settings.RequiresPath)
        {
            tag.Path = settings.Path.Replace(" ", string.Empty, StringComparison.Ordinal);
        }

        return new LibPlcTag(tag);
    }

    private sealed class LibPlcTag(Tag tag) : ILogixTag
    {
        public Task InitializeAsync(CancellationToken ct) => tag.InitializeAsync(ct);

        public Task ReadAsync(CancellationToken ct) => tag.ReadAsync(ct);

        public Task WriteAsync(CancellationToken ct) => tag.WriteAsync(ct);

        public byte[] GetBuffer() => tag.GetBuffer();

        public void SetBuffer(byte[] data) => tag.SetBuffer(data);

        public string GetString() => tag.GetString(0);

        public void SetString(string value) => tag.SetString(0, value);

        public void Dispose() => tag.Dispose();
    }
}
