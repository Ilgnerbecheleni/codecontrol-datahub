using System.Collections.ObjectModel;
using CodeControl.Application.Values;
using CodeControl.Core.Values;
using CodeControl.Core.Variables;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CodeControl.Desktop.ViewModels;

/// <summary>
/// Escrita controlada: o operador digita o valor de engenharia, confirma explicitamente e o valor é
/// enviado pelo motor de aquisição (nunca pela interface direto ao equipamento).
/// </summary>
public sealed partial class WriteValueViewModel(ValueWriteService writer) : ObservableObject
{
    private Variable _variable = null!;

    public event EventHandler<bool>? CloseRequested;

    public ObservableCollection<string> Errors { get; } = [];

    /// <summary>Mensagem de sucesso, para o aviso depois de fechar.</summary>
    public string? ResultMessage { get; private set; }

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _details = string.Empty;

    [ObservableProperty]
    private string _currentValue = "—";

    [ObservableProperty]
    private bool _isBoolean;

    [ObservableProperty]
    private bool _booleanValue;

    [ObservableProperty]
    private string _textValue = string.Empty;

    [ObservableProperty]
    private string _unit = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(WriteCommand))]
    private bool _confirmed;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(WriteCommand))]
    private bool _isWriting;

    public void Initialize(Variable variable, string deviceName, string currentValue)
    {
        ArgumentNullException.ThrowIfNull(variable);
        _variable = variable;
        Title = $"Escrever em {variable.Name}";
        Details = $"{deviceName} · {variable.Address} · {variable.DataType}";
        CurrentValue = currentValue;
        Unit = variable.Unit ?? string.Empty;
        IsBoolean = variable.DataType == DataType.Boolean;
        BooleanValue = string.Equals(currentValue, "Verdadeiro", StringComparison.Ordinal);
        TextValue = IsBoolean || currentValue == "—" ? string.Empty : currentValue;
    }

    private bool CanWrite() => Confirmed && !IsWriting;

    [RelayCommand(CanExecute = nameof(CanWrite))]
    private async Task WriteAsync()
    {
        Errors.Clear();
        VariableValue value;
        if (IsBoolean)
        {
            value = VariableValue.FromBoolean(BooleanValue);
        }
        else if (_variable.DataType == DataType.String)
        {
            value = VariableValue.FromText(TextValue);
        }
        else if (FormParser.TryParseDouble(TextValue, out var number))
        {
            value = VariableValue.FromNumber(number);
        }
        else
        {
            Errors.Add("Informe um número válido (use vírgula ou ponto para decimais).");
            return;
        }

        IsWriting = true;
        try
        {
            var result = await writer.WriteAsync(_variable.Id, value, CurrentValue);
            if (result.IsFailure)
            {
                ErrorList.Show(Errors, ErrorList.Messages(result));
                return;
            }

            if (!result.Value.Success)
            {
                Errors.Add(result.Value.Message);
                return;
            }

            ResultMessage = result.Value.Message;
            CloseRequested?.Invoke(this, true);
        }
        catch (InvalidOperationException ex)
        {
            // Ex.: serviço indisponível. Mostrado ao operador e registrado pelo cliente do pipe.
            Errors.Add(ex.Message);
        }
        finally
        {
            IsWriting = false;
        }
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);
}
