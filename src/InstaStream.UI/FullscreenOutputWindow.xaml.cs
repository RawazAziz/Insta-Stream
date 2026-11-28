using System;
using System.Windows;
using System.Windows.Input;

namespace InstaStream.UI;

public partial class FullscreenOutputWindow : Window
{
    public FullscreenOutputWindow()
    {
        InitializeComponent();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
        }
    }

    private void Window_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        Close();
    }
}
