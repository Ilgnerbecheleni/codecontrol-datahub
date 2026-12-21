using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Application.Acquisition;
using CodeControl.DataHub.Domain.Devices;
using Microsoft.Extensions.Logging;

namespace CodeControl.DataHub.Infrastructure.Connectors.ModbusTcp;

public sealed class ModbusTcpConnectorProvider(ILoggerFactory loggerFactory) : IConnectorProvider
{
    public ProtocolType Protocol => ProtocolType.ModbusTcp;

    public IDeviceConnector Create(DeviceSnapshot device) =>
        new ModbusTcpConnector(device, loggerFactory.CreateLogger<ModbusTcpConnector>());
}
