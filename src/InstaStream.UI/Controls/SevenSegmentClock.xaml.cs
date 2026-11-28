using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace InstaStream.UI.Controls;

public partial class SevenSegmentClock : UserControl
{
    public static readonly DependencyProperty TimeTextProperty = DependencyProperty.Register(
        nameof(TimeText),
        typeof(string),
        typeof(SevenSegmentClock),
        new PropertyMetadata("00:00:00", OnTimeTextChanged));

    public string TimeText
    {
        get => (string)GetValue(TimeTextProperty);
        set => SetValue(TimeTextProperty, value);
    }

    // Classic 7-segment bitmask: bit 0=A(top), 1=B(top-right), 2=C(bot-right), 3=D(bot), 4=E(bot-left), 5=F(top-left), 6=G(mid)
    private static readonly Dictionary<char, int> SegmentMasks = new()
    {
        ['0'] = 0b0111111,
        ['1'] = 0b0000110,
        ['2'] = 0b1011011,
        ['3'] = 0b1001111,
        ['4'] = 0b1100110,
        ['5'] = 0b1101101,
        ['6'] = 0b1111101,
        ['7'] = 0b0000111,
        ['8'] = 0b1111111,
        ['9'] = 0b1101111,
        ['-'] = 0b1000000,
        [' '] = 0b0000000
    };

    private static readonly Brush LitBrush = CreateFrozenBrush(Color.FromRgb(255, 255, 255));
    private static readonly Brush GhostBrush = CreateFrozenBrush(Color.FromArgb(46, 255, 255, 255));

    // Normalized beveled segment polygons inside a 32x52 digit box
    private static readonly Geometry[] SegmentGeometries =
    {
        // A (top)
        ParseGeo("M 4,2 L 28,2 L 24,7 L 8,7 Z"),
        // B (top-right)
        ParseGeo("M 29,3 L 31,6 L 31,24 L 28,25.5 L 25,23 L 25,8 Z"),
        // C (bottom-right)
        ParseGeo("M 28,26.5 L 31,28 L 31,46 L 29,49 L 25,44 L 25,29 Z"),
        // D (bottom)
        ParseGeo("M 8,45 L 24,45 L 28,50 L 4,50 Z"),
        // E (bottom-left)
        ParseGeo("M 3,28 L 6,26.5 L 7,29 L 7,44 L 3,49 L 1,46 L 1,28 Z"),
        // F (top-left)
        ParseGeo("M 3,3 L 7,8 L 7,23 L 4,25.5 L 1,24 L 1,6 Z"),
        // G (middle)
        ParseGeo("M 5,26 L 8.5,23 L 23.5,23 L 27,26 L 23.5,29 L 8.5,29 Z")
    };

    private readonly Path[][] _digits = new Path[6][];
    private readonly Ellipse[] _colons = new Ellipse[4];

    public SevenSegmentClock()
    {
        InitializeComponent();
        BuildClockElements();
        UpdateDigits(TimeText);
    }

    private static Brush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static Geometry ParseGeo(string data)
    {
        var g = Geometry.Parse(data);
        g.Freeze();
        return g;
    }

    private void BuildClockElements()
    {
        // 6 digits + 2 colons across Width=282, Height=56
        double[] digitX = { 4, 41, 98, 135, 192, 229 };
        for (int d = 0; d < 6; d++)
        {
            _digits[d] = new Path[7];
            for (int s = 0; s < 7; s++)
            {
                var p = new Path
                {
                    Data = SegmentGeometries[s],
                    Fill = GhostBrush,
                    SnapsToDevicePixels = true
                };
                p.RenderTransform = new TranslateTransform(digitX[d], 2);
                ClockCanvas.Children.Add(p);
                _digits[d][s] = p;
            }
        }

        double[] colonX = { 82, 176 };
        double[] colonY = { 16, 35 };
        int idx = 0;
        for (int c = 0; c < 2; c++)
        {
            for (int r = 0; r < 2; r++)
            {
                var dot = new Ellipse
                {
                    Width = 5.5,
                    Height = 5.5,
                    Fill = LitBrush,
                    Margin = new Thickness(colonX[c], colonY[r], 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top
                };
                ClockCanvas.Children.Add(dot);
                _colons[idx++] = dot;
            }
        }
    }

    private static void OnTimeTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SevenSegmentClock clock)
        {
            clock.UpdateDigits(e.NewValue as string);
        }
    }

    private void UpdateDigits(string? text)
    {
        string raw = string.IsNullOrWhiteSpace(text) ? "00:00:00" : text.Trim();
        var clean = new char[6];
        int ci = 0;
        foreach (char ch in raw)
        {
            if (ch == ':') continue;
            if (ci < 6) clean[ci++] = ch;
        }
        while (ci < 6) clean[ci++] = ' ';

        for (int d = 0; d < 6; d++)
        {
            int mask = SegmentMasks.TryGetValue(clean[d], out int m) ? m : 0;
            for (int s = 0; s < 7; s++)
            {
                _digits[d][s].Fill = (mask & (1 << s)) != 0 ? LitBrush : GhostBrush;
            }
        }
    }
}
