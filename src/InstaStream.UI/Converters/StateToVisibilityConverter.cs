using System;
using System.Globalization;
using System.Windows.Data;
using InstaStream.Core.Domain;

namespace InstaStream.UI;

public class StateToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is PlaybackState state && parameter is string targetState)
        {
            if (Enum.TryParse<PlaybackState>(targetState, out var target))
            {
                return state == target ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            }
        }
        return System.Windows.Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}