using System.Windows;
using CodeControl.Core.Licensing;
using CodeControl.Desktop.ViewModels;
using CodeControl.Desktop.ViewModels.Licensing;

namespace CodeControl.Desktop;

/// <summary>Licenciamento no teste de fumaça: instalação nova em avaliação, código da máquina e recusa de chave inválida.</summary>
internal sealed partial class SmokeTest
{
    private async Task CaptureLicensingAsync(Window window, ShellViewModel shell)
    {
        shell.Open("licensing");
        await Task.Delay(1200);
        if (shell.SelectedDocument is not LicensingViewModel page)
        {
            RecordFailure("A tela Licenciamento não abriu.");
            return;
        }

        await page.ReloadAsync();
        Check(page.EditionName == LicenseEdition.Trial.DisplayName() || page.EditionName == LicenseEdition.Development.DisplayName(),
            $"Instalação nova deveria estar em avaliação (ou desenvolvimento), está em {page.EditionName}: {page.StatusText}");
        Check(page.MachineCode.Length == 19, $"Código da máquina inesperado: '{page.MachineCode}'.");
        Check(page.Features.All(f => f.Included), "A avaliação deveria liberar todos os recursos.");
        Log($"Licença: {page.EditionName} · {page.StatusText} · máquina {page.MachineCode}.");
        await CaptureAsync(window, "99-licenciamento.png");

        // Chave inválida: recusada pelo serviço, sem mudar a licença em uso.
        page.LicenseText = "CCDH-LIC-1.chave-de-teste.invalida";
        await page.ActivateAsync();
        Check(page.MessageSuccess == false && page.Message is not null, "Uma chave inválida deveria ser recusada com mensagem.");
        Check(page.EditionName == LicenseEdition.Trial.DisplayName() || page.EditionName == LicenseEdition.Development.DisplayName(), "A licença em uso não pode mudar com uma chave inválida.");
        await CaptureAsync(window, "99b-licenciamento-chave-invalida.png");
        page.LicenseText = string.Empty;
    }
}
