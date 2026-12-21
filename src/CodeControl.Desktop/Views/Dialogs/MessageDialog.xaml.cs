using System.Windows;

namespace CodeControl.Desktop.Views.Dialogs;

public enum MessageDialogKind
{
    Info,
    Question,
    Danger,
    Error,
}

/// <summary>Caixa de mensagem com a identidade visual do produto (o MessageBox do Windows destoa do tema).</summary>
public partial class MessageDialog
{
    public MessageDialog(string title, string message, string confirmText, string? cancelText, MessageDialogKind kind)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmText;
        if (cancelText is null)
        {
            CancelButton.Visibility = Visibility.Collapsed;
            ConfirmButton.IsCancel = true;
        }
        else
        {
            CancelButton.Content = cancelText;
        }

        var (glyph, brush, soft) = kind switch
        {
            MessageDialogKind.Danger => ("\uE7BA", "Brush.Danger", "Brush.DangerSoft"),
            MessageDialogKind.Error => ("\uE783", "Brush.Danger", "Brush.DangerSoft"),
            MessageDialogKind.Question => ("\uE897", "Brush.Accent", "Brush.AccentSoft"),
            _ => ("\uE946", "Brush.Accent", "Brush.AccentSoft"),
        };
        IconGlyph.Text = glyph;
        IconGlyph.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, brush);
        IconBadge.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, soft);
        if (kind == MessageDialogKind.Danger)
        {
            ConfirmButton.Style = (Style)FindResource("Button.Danger");
        }
    }

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
