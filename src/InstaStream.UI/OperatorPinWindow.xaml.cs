using System.Windows;

namespace InstaStream.UI;

public partial class OperatorPinWindow : Window
{
    public string EnteredPin { get; private set; } = string.Empty;

    public OperatorPinWindow(string? message = null)
    {
        InitializeComponent();
        if (!string.IsNullOrWhiteSpace(message))
        {
            HintText.Text = message;
        }
        Loaded += (_, _) => PinBox.Focus();
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        EnteredPin = PinBox.Password;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
