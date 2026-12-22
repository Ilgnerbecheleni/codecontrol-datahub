using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using CodeControl.Application.Api;
using CodeControl.Contracts;
using CodeControl.Desktop.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace CodeControl.Desktop;

/// <summary>
/// Etapa 10: API REST. Gera o token e liga a API pela camada de aplicação (o que a tela Configurações faz);
/// com o serviço do Windows, confere por HTTP real que ela responde com valores e recusa pedidos sem token.
/// </summary>
internal sealed partial class SmokeTest
{
    private const int ApiPort = 8095;

    private async Task CheckRestApiAsync(IServiceProvider services, Window window, ShellViewModel shell)
    {
        var api = services.GetRequiredService<RestApiService>();
        var token = await api.GenerateTokenAsync();
        Check(token.IsSuccess, "Gerar token da API: " + token.ErrorMessage);
        var saved = await api.SaveAsync(true, ApiPort, false);
        Check(saved.IsSuccess, "Ligar a API REST: " + saved.ErrorMessage);
        if (token.IsFailure || saved.IsFailure)
        {
            return;
        }

        var runtime = services.GetRequiredService<IRuntimeClient>();
        if (runtime.HostKind == RuntimeHostKind.Service)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var url = $"http://127.0.0.1:{ApiPort}/api/v1/variables";
            string? body = null;
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline && body is null)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
                    using var response = await http.SendAsync(request);
                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        body = await response.Content.ReadAsStringAsync();
                    }
                }
                catch (HttpRequestException)
                {
                }

                if (body is null)
                {
                    await Task.Delay(500);
                }
            }

            Check(body is not null, $"A API REST do serviço deveria responder em {url} em até 20 s.");
            if (body is not null)
            {
                using var json = JsonDocument.Parse(body);
                var rows = json.RootElement.GetArrayLength();
                var good = json.RootElement.EnumerateArray().Count(r => r.GetProperty("quality").GetString() == "Good");
                Check(rows > 0 && good > 0, $"A API deveria listar variáveis com valor: {rows} linhas, {good} GOOD.");
                using var anonymous = await http.GetAsync(url);
                Check(anonymous.StatusCode == HttpStatusCode.Unauthorized, $"Sem token a API deveria responder 401, respondeu {(int)anonymous.StatusCode}.");
                Log($"API REST: {url} respondeu {rows} variáveis ({good} GOOD); sem token = 401.");
            }
        }
        else
        {
            Log("API REST: configurada (só é servida pelo serviço do Windows; neste modo não há verificação HTTP).");
        }

        shell.Open("settings");
        await Task.Delay(1200);
        if (shell.SelectedDocument is not SettingsViewModel page)
        {
            RecordFailure("A tela Configurações não abriu.");
            return;
        }

        await page.EnsureLoadedAsync();
        await page.LoadApiAsync();
        Check(page.ApiEnabled && page.ApiTokenInfo.Contains('…', StringComparison.Ordinal), "A tela deveria mostrar a API ligada e o final do token: " + page.ApiTokenInfo);
        if (FindByName(window, "RestApiCard") is FrameworkElement card)
        {
            card.BringIntoView();
            await Task.Delay(400);
        }

        await CaptureAsync(window, "39-configuracoes-api-rest.png");
    }

    private static DependencyObject? FindByName(DependencyObject root, string name)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement element && element.Name == name)
            {
                return element;
            }

            if (FindByName(child, name) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
