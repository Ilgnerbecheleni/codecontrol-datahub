using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using CodeControl.Api;
using CodeControl.Application.Api;
using CodeControl.Application.Devices;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Core.Abstractions;
using CodeControl.Core.Api;
using CodeControl.Core.Simulation;
using CodeControl.Core.Values;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace CodeControl.IntegrationTests;

/// <summary>API REST de leitura: token obrigatório, só GET, valores do motor e configuração aplicada sem reiniciar.</summary>
public sealed class RestApiTests : IAsyncLifetime
{
    private readonly int _port = ModbusTcpTests.FreePort();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private TestEnvironment _env = null!;
    private RestApiHost _host = null!;

    private IRuntimeClient Runtime => _env.Get<IRuntimeClient>();

    public async ValueTask InitializeAsync()
    {
        _env = TestEnvironment.Create();
        await _env.SignInAdminAsync();
        _host = new RestApiHost(_env.Get<ISettingsRepository>(), Runtime, _env.Get<IVariableRepository>(), _env.Get<IDeviceRepository>(), NullLogger<RestApiHost>.Instance, _env.Get<IStorageRuntime>())
        {
            PollInterval = TimeSpan.FromMilliseconds(100),
        };
        await _host.StartAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync(CancellationToken.None);
        _host.Dispose();
        _http.Dispose();
        await Runtime.StopAsync();
        await _env.DisposeAsync();
        TestEnvironment.DeleteDirectory(_env.Root);
    }

    [Fact]
    public async Task ServesLiveValues_OnlyWithToken_AndAppliesSettingsWithoutRestart()
    {
        var device = (await _env.Get<DeviceService>().CreateAsync(TestEnvironment.SimulatedDevice("Forno API"))).Value;
        var variable = TestEnvironment.SimulatedVariable(device.Id, "Temperatura", new SimulatorSignalSettings(SimulatorSignalType.Constant, 80, 80));
        variable.Unit = "°C";
        var created = await _env.Get<VariableService>().CreateAsync(variable);
        created.IsSuccess.ShouldBeTrue(created.ErrorMessage);
        await Runtime.StartAsync();

        var api = _env.Get<RestApiService>();
        (await api.SaveAsync(true, _port, false)).IsFailure.ShouldBeTrue("sem token a API não pode ser ligada");
        var token = (await api.GenerateTokenAsync()).Value;
        token.ShouldStartWith(RestApiSettings.TokenPrefix);
        var stored = await _env.Get<ISettingsRepository>().GetAsync(RestApiSettings.SettingsKey);
        stored.ShouldNotBeNull().ShouldNotContain(token); // só o hash é gravado
        (await api.SaveAsync(true, _port, false)).IsSuccess.ShouldBeTrue();
        // O primeiro Kestrel do processo pode demorar no agente Windows (JIT a frio): margem maior só para subir.
        await Eventually.GetAsync(() => _host.ListeningOn, l => l is not null, timeoutMs: 20000);

        var baseUrl = $"http://127.0.0.1:{_port}";
        (await _http.GetAsync($"{baseUrl}/health")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await _http.GetAsync($"{baseUrl}/api/v1/variables")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Send(HttpMethod.Get, $"{baseUrl}/api/v1/variables", "ccdh_errado")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Send(HttpMethod.Post, $"{baseUrl}/api/v1/variables", token)).StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);

        await Eventually.GetAsync(() => Runtime.GetVariableSnapshots(), s => s.Count == 1 && s[0].Quality == DataQuality.Good);
        using (var variables = await GetJson($"{baseUrl}/api/v1/variables", token))
        {
            var row = variables.RootElement.EnumerateArray().Single();
            row.GetProperty("name").GetString().ShouldBe("Temperatura");
            row.GetProperty("device").GetString().ShouldBe("Forno API");
            row.GetProperty("unit").GetString().ShouldBe("°C");
            row.GetProperty("quality").GetString().ShouldBe("Good");
            row.GetProperty("value").GetDouble().ShouldBe(80);
            row.GetProperty("writable").GetBoolean().ShouldBeFalse();
        }

        using (var one = await GetJson($"{baseUrl}/api/v1/variables/{created.Value.Id}", token))
        {
            one.RootElement.GetProperty("id").GetGuid().ShouldBe(created.Value.Id);
        }

        (await Send(HttpMethod.Get, $"{baseUrl}/api/v1/variables/{Guid.NewGuid()}", token)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using (var status = await GetJson($"{baseUrl}/api/v1/status", token))
        {
            status.RootElement.GetProperty("acquisition").GetString().ShouldBe("Running");
            status.RootElement.GetProperty("devices").GetInt32().ShouldBe(1);
        }

        using (var devices = await GetJson($"{baseUrl}/api/v1/devices", token))
        {
            devices.RootElement.EnumerateArray().Single().GetProperty("state").GetString().ShouldBe("Connected");
        }

        (await Send(HttpMethod.Get, $"{baseUrl}/api/v1/history/{created.Value.Id}?from=2026-01-02T00:00:00Z&to=2026-01-01T00:00:00Z", token)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using (var history = await GetJson($"{baseUrl}/api/v1/history/{created.Value.Id}", token))
        {
            history.RootElement.GetProperty("rows").ValueKind.ShouldBe(JsonValueKind.Array);
        }

        // Token trocado: o antigo para de valer na hora, sem reiniciar o servidor.
        var newToken = (await api.GenerateTokenAsync()).Value;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((await Send(HttpMethod.Get, $"{baseUrl}/api/v1/status", token)).StatusCode != HttpStatusCode.Unauthorized)
        {
            DateTime.UtcNow.ShouldBeLessThan(deadline, "o token antigo deveria deixar de valer");
            await Task.Delay(100);
        }

        (await Send(HttpMethod.Get, $"{baseUrl}/api/v1/status", newToken)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await api.SaveAsync(false, _port, false)).IsSuccess.ShouldBeTrue();
        await Eventually.GetAsync(() => _host.ListeningOn, l => l is null);
        using var fresh = new HttpClient { Timeout = TimeSpan.FromSeconds(5) }; // sem conexão keep-alive reaproveitada
        await Should.ThrowAsync<HttpRequestException>(() => fresh.GetAsync($"{baseUrl}/health"));
    }

    private async Task<HttpResponseMessage> Send(HttpMethod method, string url, string token)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _http.SendAsync(request);
    }

    private async Task<JsonDocument> GetJson(string url, string token)
    {
        using var response = await Send(HttpMethod.Get, url, token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }
}
