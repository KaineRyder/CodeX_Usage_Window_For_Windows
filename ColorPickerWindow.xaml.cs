using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WpfButton = System.Windows.Controls.Button;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace CodeXUsageFloat;

public partial class ColorPickerWindow : Window
{
    private static readonly Regex HexPattern = new("^[0-9A-Fa-f]{6}$", RegexOptions.Compiled);
    private bool _suppressTextChanged;
    private string _normalizedHex = "#FF921F";

    public string SelectedColorHex { get; private set; } = "#FF921F";

    public ColorPickerWindow(string initialHex, string stateLabel, bool isDark)
    {
        InitializeComponent();
        ApplyTheme(isDark);

        StateLabelText.Text = stateLabel;
        _normalizedHex = NormalizeOrDefault(initialHex);
        SelectedColorHex = _normalizedHex;
        HexInput.Text = _normalizedHex;
        UpdatePreview();
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        HexInput.Focus();
        HexInput.SelectAll();
    }

    private void Window_KeyDown(object sender, WpfKeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CancelButton_Click(sender, e);
        }
        else if (e.Key == Key.Enter && HexInput.IsKeyboardFocused)
        {
            ApplyButton_Click(sender, e);
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            DragMove();
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryNormalize(HexInput.Text, out var value))
        {
            ValidationText.Text = "请输入 6 位十六进制色值，例如 #FF921F";
            ValidationText.Foreground = GetResourceBrush("PickerDangerBrush");
            HexInput.Focus();
            HexInput.SelectAll();
            return;
        }

        SelectedColorHex = value;
        DialogResult = true;
        Close();
    }

    private void PresetButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfButton button || !TryNormalize(button.Tag?.ToString(), out var value))
        {
            return;
        }

        _normalizedHex = value;
        _suppressTextChanged = true;
        HexInput.Text = value;
        _suppressTextChanged = false;
        ValidationText.Text = "已选择推荐色，可继续输入 HEX 微调";
        ValidationText.Foreground = GetResourceBrush("PickerMutedBrush");
        UpdatePreview();
    }

    private void HexInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressTextChanged)
        {
            return;
        }

        if (TryNormalize(HexInput.Text, out var value))
        {
            _normalizedHex = value;
            ValidationText.Text = "颜色格式有效";
            ValidationText.Foreground = GetResourceBrush("PickerAccentBrush");
            UpdatePreview();
        }
        else
        {
            ValidationText.Text = "请输入 6 位十六进制色值，例如 #FF921F";
            ValidationText.Foreground = GetResourceBrush("PickerDangerBrush");
        }
    }

    private void HexInput_KeyDown(object sender, WpfKeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyButton_Click(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CancelButton_Click(sender, e);
            e.Handled = true;
        }
    }

    private static bool TryNormalize(string? raw, out string normalized)
    {
        var value = (raw ?? string.Empty).Trim();
        if (value.StartsWith('#'))
        {
            value = value[1..];
        }

        if (!HexPattern.IsMatch(value))
        {
            normalized = string.Empty;
            return false;
        }

        normalized = $"#{value.ToUpperInvariant()}";
        return true;
    }

    private static string NormalizeOrDefault(string? value) =>
        TryNormalize(value, out var normalized) ? normalized : "#FF921F";

    private void UpdatePreview()
    {
        PreviewSwatch.Background = ParseBrush(_normalizedHex);
        PreviewHexText.Text = _normalizedHex;
    }

    private void ApplyTheme(bool dark)
    {
        SetResourceColor("PickerCardBrush", dark ? "#202427" : "#FFFCF7");
        SetResourceColor("PickerInkBrush", dark ? "#F4F0E9" : "#151515");
        SetResourceColor("PickerMutedBrush", dark ? "#B7B0A5" : "#6F6A63");
        SetResourceColor("PickerControlBrush", dark ? "#2A2F33" : "#F2EEE7");
        SetResourceColor("PickerBorderBrush", dark ? "#485057" : "#DED8CF");
        SetResourceColor("PickerHoverBrush", dark ? "#343B40" : "#E8E1D7");
        SetResourceColor("PickerAccentBrush", dark ? "#FFAA4D" : "#FF921F");
        SetResourceColor("PickerDangerBrush", dark ? "#F28A92" : "#D94A56");
    }

    private void SetResourceColor(string key, string hex)
    {
        if (Resources[key] is SolidColorBrush brush && !brush.IsFrozen)
        {
            brush.Color = ParseColor(hex);
        }
        else
        {
            Resources[key] = new SolidColorBrush(ParseColor(hex));
        }
    }

    private WpfBrush GetResourceBrush(string key) =>
        Resources[key] as WpfBrush ?? new SolidColorBrush(Colors.Gray);

    private static SolidColorBrush ParseBrush(string hex) => new(ParseColor(hex));

    private static WpfColor ParseColor(string hex) =>
        (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString(hex)!;
}
