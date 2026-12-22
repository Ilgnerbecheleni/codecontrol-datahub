using System.Windows;
using CodeControl.Core.Devices;
using CodeControl.Core.Variables;
using CodeControl.Desktop.ViewModels;
using CodeControl.Desktop.ViewModels.Mqtt;
using CodeControl.Desktop.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;

namespace CodeControl.Desktop.Services;

public interface IDialogService
{
    bool Confirm(string title, string message, string confirmText = "Confirmar", bool danger = false);

    void ShowError(string title, string message);

    void ShowInfo(string title, string message);

    /// <summary>Abre o editor de dispositivo. Retorna o dispositivo salvo ou null se cancelado.</summary>
    Task<Device?> EditDeviceAsync(Device? device);

    /// <summary>Abre o editor de variável. Retorna a variável salva ou null se cancelado.</summary>
    Task<Variable?> EditVariableAsync(Variable? variable, Guid? deviceId);

    /// <summary>Abre a escrita controlada de valor. Retorna a mensagem de sucesso ou null se cancelado.</summary>
    string? WriteValue(Variable variable, string deviceName, string currentValue);

    /// <summary>
    /// Abre um editor na moldura padrão de diálogo. <paramref name="initialize"/> prepara o view model antes de mostrar.
    /// Retorna o view model se o usuário salvou, ou null se cancelou.
    /// </summary>
    Task<TViewModel?> EditAsync<TViewModel>(Func<TViewModel, Task> initialize, double width = 720, double height = 680)
        where TViewModel : class, IEditorDialog;

    /// <summary>Copia um texto para a área de transferência. Retorna false se ela estiver ocupada por outro programa.</summary>
    bool CopyText(string text);

    /// <summary>Pergunta onde salvar um arquivo. Retorna o caminho escolhido ou null se cancelado.</summary>
    string? SaveFile(string title, string filter, string fileName);

    /// <summary>Pergunta qual arquivo abrir. Retorna o caminho escolhido ou null se cancelado.</summary>
    string? OpenFile(string title, string filter);
}

public sealed class DialogService(IServiceProvider services) : IDialogService
{
    public bool Confirm(string title, string message, string confirmText = "Confirmar", bool danger = false)
    {
        var dialog = new MessageDialog(title, message, confirmText, "Cancelar", danger ? MessageDialogKind.Danger : MessageDialogKind.Question)
        {
            Owner = ActiveWindow(),
        };
        return dialog.ShowDialog() == true;
    }

    public void ShowError(string title, string message) =>
        new MessageDialog(title, message, "Fechar", null, MessageDialogKind.Error) { Owner = ActiveWindow() }.ShowDialog();

    public void ShowInfo(string title, string message) =>
        new MessageDialog(title, message, "OK", null, MessageDialogKind.Info) { Owner = ActiveWindow() }.ShowDialog();

    public async Task<Device?> EditDeviceAsync(Device? device)
    {
        var vm = services.GetRequiredService<DeviceEditorViewModel>();
        await vm.InitializeAsync(device);
        var window = new DeviceEditorWindow { DataContext = vm, Owner = ActiveWindow() };
        vm.CloseRequested += (_, ok) => CloseDialog(window, ok);
        return window.ShowDialog() == true ? vm.Saved : null;
    }

    public async Task<Variable?> EditVariableAsync(Variable? variable, Guid? deviceId)
    {
        var vm = services.GetRequiredService<VariableEditorViewModel>();
        await vm.InitializeAsync(variable, deviceId);
        var window = new VariableEditorWindow { DataContext = vm, Owner = ActiveWindow() };
        vm.CloseRequested += (_, ok) => CloseDialog(window, ok);
        return window.ShowDialog() == true ? vm.Saved : null;
    }

    public string? WriteValue(Variable variable, string deviceName, string currentValue)
    {
        var vm = services.GetRequiredService<WriteValueViewModel>();
        vm.Initialize(variable, deviceName, currentValue);
        var window = new WriteValueWindow { DataContext = vm, Owner = ActiveWindow() };
        vm.CloseRequested += (_, ok) => CloseDialog(window, ok);
        return window.ShowDialog() == true ? vm.ResultMessage : null;
    }

    public async Task<TViewModel?> EditAsync<TViewModel>(Func<TViewModel, Task> initialize, double width = 720, double height = 680)
        where TViewModel : class, IEditorDialog
    {
        ArgumentNullException.ThrowIfNull(initialize);
        var vm = services.GetRequiredService<TViewModel>();
        await initialize(vm);
        var window = new EditorDialogWindow { DataContext = vm, Owner = ActiveWindow(), Width = width, Height = height };
        vm.CloseRequested += (_, ok) => CloseDialog(window, ok);
        return window.ShowDialog() == true ? vm : null;
    }

    public bool CopyText(string text)
    {
        try
        {
            Clipboard.SetText(text);
            return true;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return false; // área de transferência aberta por outro programa
        }
    }

    public string? SaveFile(string title, string filter, string fileName)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = title,
            Filter = filter,
            FileName = fileName,
            AddExtension = true,
            OverwritePrompt = true,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        return dialog.ShowDialog(ActiveWindow()) == true ? dialog.FileName : null;
    }

    public string? OpenFile(string title, string filter)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true, Multiselect = false };
        return dialog.ShowDialog(ActiveWindow()) == true ? dialog.FileName : null;
    }

    /// <summary>Fecha o diálogo uma única vez (o botão Cancelar com IsCancel e o comando podem disparar juntos).</summary>
    private static void CloseDialog(Window window, bool ok)
    {
        if (window.IsVisible)
        {
            window.DialogResult = ok;
        }
    }

    private static Window? ActiveWindow()
    {
        var app = System.Windows.Application.Current;
        return app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? app.MainWindow;
    }
}
