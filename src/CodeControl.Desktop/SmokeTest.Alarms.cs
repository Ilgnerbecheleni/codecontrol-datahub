using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using CodeControl.Application.Alarms;
using CodeControl.Application.Mqtt;
using CodeControl.Application.Variables;
using CodeControl.Contracts;
using CodeControl.Core.Alarms;
using CodeControl.Desktop.ViewModels;
using CodeControl.Desktop.ViewModels.Alarms;
using CodeControl.Desktop.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;

namespace CodeControl.Desktop;

/// <summary>
/// Etapa 7 no teste de fumaça: cadastra alarmes, grupo e SMTP pelos serviços das telas, aponta o SMTP para um
/// servidor de teste local (neste processo), confere ativação, e-mail entregue, reconhecimento e histórico,
/// e captura as telas de alarmes e notificações.
/// </summary>
internal sealed partial class SmokeTest
{
    private async Task CaptureAlarmsAsync(IServiceProvider services, Window window, ShellViewModel shell)
    {
        using var smtp = new FakeSmtpServer();
        smtp.Start();
        Log($"Alarmes: servidor SMTP de teste em 127.0.0.1:{smtp.Port}");

        var config = services.GetRequiredService<AlarmConfigurationService>();
        var operations = services.GetRequiredService<AlarmOperationsService>();
        var variables = await services.GetRequiredService<VariableService>().ListAsync();
        Guid VariableId(string name) => variables.First(v => v.Name == name).Id;

        var saved = await config.SaveSmtpAsync(new SmtpSettings
        {
            Enabled = true,
            Host = "127.0.0.1",
            Port = smtp.Port,
            Security = SmtpSecurity.None,
            FromAddress = "datahub@codecontrol.local",
            FromName = "CodeControl DataHub (teste)",
        }, SecretUpdate.Clear);
        Check(saved.IsSuccess, "Salvar SMTP: " + saved.ErrorMessage);

        var group = await config.SaveGroupAsync(new NotificationGroup { Name = "Manutenção turno A", Recipients = ["manutencao@codecontrol.local", "supervisor@codecontrol.local"] });
        Check(group.IsSuccess, "Salvar grupo: " + group.ErrorMessage);
        var groupId = group.IsSuccess ? group.Value.Id : (Guid?)null;

        async Task<AlarmDefinition?> Save(AlarmDefinition alarm)
        {
            var result = await config.SaveAlarmAsync(alarm);
            Check(result.IsSuccess, $"Salvar alarme '{alarm.Name}': {result.ErrorMessage}");
            return result.IsSuccess ? result.Value : null;
        }

        var oven = await Save(new AlarmDefinition
        {
            Name = "Forno acima de 790 °C",
            Kind = AlarmKind.High,
            VariableId = VariableId("Temperatura do forno"),
            Limit = 790,
            Hysteresis = 2,
            Priority = AlarmPriority.High,
            NotificationGroupId = groupId,
            NotifyOnNormalization = true,
            Message = "{VariableName} em {Value} (limite {Limit}). Verificar queimadores.",
        });
        await Save(new AlarmDefinition
        {
            Name = "Temperatura crítica do forno",
            Kind = AlarmKind.HighHigh,
            VariableId = VariableId("Temperatura do forno"),
            Limit = 900,
            Priority = AlarmPriority.Critical,
            NotificationGroupId = groupId,
        });
        await Save(new AlarmDefinition
        {
            Name = "Bomba de recalque ligada",
            Kind = AlarmKind.DigitalState,
            VariableId = VariableId("Bomba ligada"),
            DigitalState = true,
            Priority = AlarmPriority.Info,
            RequiresAcknowledgement = false,
            NotifyOnActivation = false,
        });
        await Save(new AlarmDefinition
        {
            Name = "Nível baixo do reservatório",
            Kind = AlarmKind.Low,
            VariableId = VariableId("Nível"),
            Limit = 30,
            Hysteresis = 1,
            ActivationDelaySeconds = 3,
            Priority = AlarmPriority.Medium,
            NotificationGroupId = groupId,
        });
        if (oven is null)
        {
            return;
        }

        // O motor (serviço ou integrado) recarrega o cadastro e avalia a cada segundo.
        IReadOnlyList<ActiveAlarm> active = [];
        var activated = await WaitForAsync(async () =>
        {
            active = await operations.GetActiveAsync();
            return active.Any(a => a.AlarmId == oven.Id);
        }, TimeSpan.FromSeconds(40));
        Check(activated, "O alarme do forno (senoide 780–820 °C, limite 790) deveria ativar.");
        Log($"Alarmes ativos: {string.Join(", ", active.Select(a => $"{a.Name} [{a.State}]"))}");

        var delivered = await WaitForAsync(() => Task.FromResult(smtp.Messages.Any(m => m.Contains("Forno acima de 790", StringComparison.Ordinal))), TimeSpan.FromSeconds(45));
        Check(delivered, $"O e-mail do alarme deveria chegar ao servidor SMTP de teste (recebidos: {smtp.Messages.Count}).");
        if (smtp.Messages.FirstOrDefault(m => m.Contains("Forno acima de 790", StringComparison.Ordinal)) is { } mail)
        {
            Check(mail.Contains("RCPT TO:<manutencao@codecontrol.local>", StringComparison.OrdinalIgnoreCase) && mail.Contains("RCPT TO:<supervisor@codecontrol.local>", StringComparison.OrdinalIgnoreCase),
                "O e-mail deveria ir para os dois destinatários do grupo.");
            Check(mail.Contains("Temperatura do forno em", StringComparison.Ordinal), "A mensagem deveria trazer os campos dinâmicos preenchidos.");
            Log("Alarmes: e-mail de ativação entregue ao SMTP de teste.");
        }

        shell.Open("alarms");
        await Task.Delay(2000);
        if (shell.SelectedDocument is not AlarmsViewModel page)
        {
            RecordFailure("A tela Alarmes não abriu.");
            return;
        }

        Check(page.HasActive, "A tela de alarmes deveria listar os alarmes ativos.");
        Check(shell.AlarmStatusKind != "none", "A barra de status deveria indicar alarmes ativos.");
        await CaptureAsync(window, "80-alarmes-ativos.png");

        page.AckComment = "Queimador 2 ajustado pela manutenção";
        var row = page.Active.FirstOrDefault(r => r.Id == oven.Id);
        Check(row is not null, "O alarme do forno deveria aparecer na tela.");
        if (row is not null)
        {
            await page.AcknowledgeCommand.ExecuteAsync(row);
            var acked = await WaitForAsync(async () => (await operations.GetActiveAsync()).Any(a => a.AlarmId == oven.Id && a.AcknowledgedBy == "admin")
                || !(await operations.GetActiveAsync()).Any(a => a.AlarmId == oven.Id), TimeSpan.FromSeconds(10));
            Check(acked, "O reconhecimento deveria ficar registrado com o usuário logado.");
            await page.RefreshActiveAsync();
            await Task.Delay(800);
            await CaptureAsync(window, "81-alarmes-reconhecido.png");
        }

        page.ShowActive = false;
        page.ShowHistory = true;
        await page.QueryEventsCommand.ExecuteAsync(null);
        await Task.Delay(800);
        Check(page.Events.Any(e => e.EventType == AlarmEventType.Activated) && page.Events.Any(e => e.EventType == AlarmEventType.Acknowledged && e.User == "admin"),
            "O histórico deveria ter a ativação e o reconhecimento com o usuário.");
        await CaptureAsync(window, "82-alarmes-historico.png");

        page.ShowHistory = false;
        page.ShowConfig = true;
        await Task.Delay(800);
        Check(page.Definitions.Count == 4, $"Esperados 4 alarmes no cadastro, encontrados {page.Definitions.Count}.");
        await CaptureAsync(window, "83-alarmes-cadastro.png");

        var editor = services.GetRequiredService<AlarmEditorViewModel>();
        await editor.InitializeAsync(oven);
        await CaptureDialogAsync(new EditorDialogWindow { DataContext = editor, Owner = window, Width = 760, Height = 820 }, "84-editor-alarme.png");

        shell.Open("notifications");
        await Task.Delay(1500);
        if (shell.SelectedDocument is NotificationsViewModel notifications)
        {
            notifications.TestRecipient = "teste@codecontrol.local";
            await notifications.SendTestCommand.ExecuteAsync(null);
            Check(notifications.MessageSuccess, "E-mail de teste: " + notifications.Message);
            Check(smtp.Messages.Any(m => m.Contains("RCPT TO:<teste@codecontrol.local>", StringComparison.OrdinalIgnoreCase)), "O e-mail de teste deveria chegar ao SMTP de teste.");
            await notifications.RefreshSendsAsync();
            Check(notifications.Sends.Any(s => s.Status == NotificationStatus.Sent), "A lista de envios deveria mostrar envios concluídos.");
            await Task.Delay(800);
            await CaptureAsync(window, "85-notificacoes.png");

            var groupEditor = services.GetRequiredService<NotificationGroupEditorViewModel>();
            groupEditor.Initialize((await config.ListGroupsAsync())[0]);
            await CaptureDialogAsync(new EditorDialogWindow { DataContext = groupEditor, Owner = window, Width = 560, Height = 520 }, "86-editor-grupo.png");
        }
        else
        {
            RecordFailure("A tela Notificações não abriu.");
        }

        Log($"Alarmes: {smtp.Messages.Count} e-mail(s) recebidos pelo SMTP de teste.");
    }

    private static async Task<bool> WaitForAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return true;
            }

            await Task.Delay(500);
        }

        return false;
    }

    /// <summary>
    /// Servidor SMTP mínimo, só para o teste de fumaça: aceita qualquer mensagem e guarda a conversa inteira
    /// (comandos e conteúdo) para conferência. Não autentica, não usa TLS e escuta só em 127.0.0.1.
    /// </summary>
    private sealed class FakeSmtpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();

        public ConcurrentQueue<string> Messages { get; } = new();

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public void Start()
        {
            _listener.Start();
            _ = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (SocketException)
                {
                    return;
                }

                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII);
                    using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
                    var transcript = new StringBuilder();
                    await writer.WriteLineAsync("220 smoke-smtp ESMTP pronto");
                    while (await reader.ReadLineAsync(_cts.Token) is { } line)
                    {
                        transcript.AppendLine(line);
                        var command = line.Length >= 4 ? line[..4].ToUpperInvariant() : line.ToUpperInvariant();
                        switch (command)
                        {
                            case "EHLO":
                                await writer.WriteLineAsync("250-smoke-smtp");
                                await writer.WriteLineAsync("250 8BITMIME");
                                break;
                            case "HELO":
                                await writer.WriteLineAsync("250 smoke-smtp");
                                break;
                            case "DATA":
                                await writer.WriteLineAsync("354 envie a mensagem");
                                while (await reader.ReadLineAsync(_cts.Token) is { } data && data != ".")
                                {
                                    transcript.AppendLine(data);
                                }

                                Messages.Enqueue(DecodeTranscript(transcript.ToString()));
                                transcript.Clear();
                                await writer.WriteLineAsync("250 mensagem aceita");
                                break;
                            case "QUIT":
                                await writer.WriteLineAsync("221 tchau");
                                return;
                            default:
                                await writer.WriteLineAsync("250 ok");
                                break;
                        }
                    }
                }
                catch (IOException)
                {
                }
                catch (OperationCanceledException)
                {
                }
            }
        }

        /// <summary>Assunto e corpo podem vir em quoted-printable ou base64 (acentos); decodifica para conferir o texto.</summary>
        private static string DecodeTranscript(string raw)
        {
            var decoded = new StringBuilder(raw);
            try
            {
                var message = MimeKit.MimeMessage.Load(new MemoryStream(Encoding.ASCII.GetBytes(raw[raw.IndexOf("DATA", StringComparison.OrdinalIgnoreCase)..].Split('\n', 2)[1])));
                decoded.AppendLine().AppendLine(message.Subject).AppendLine(message.TextBody);
            }
            catch (FormatException)
            {
            }

            return decoded.ToString();
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _listener.Dispose();
            _cts.Dispose();
        }
    }
}
