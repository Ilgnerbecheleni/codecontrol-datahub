namespace CodeControl.DataHub.Application.Abstractions;

/// <summary>Avisa a aquisição que o cadastro mudou, para ela reconciliar os workers sem esperar o próximo ciclo.</summary>
public interface IDeviceChangeNotifier
{
    void NotifyChanged();
}
