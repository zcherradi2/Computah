using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Assist;

/// A small dark one-line question (rename a canvas, set its icon…): Enter keeps it, Esc cancels.
static class TextPrompt
{
    public static string? Ask(Window? owner, string question, string initial, string? note = null)
    {
        var fg = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xEE));
        var muted = new SolidColorBrush(Color.FromRgb(0x8C, 0x8C, 0x96));
        var box = new TextBox
        {
            Text = initial, Background = new SolidColorBrush(Color.FromRgb(0x27, 0x28, 0x2D)), Foreground = fg, CaretBrush = fg,
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 7, 8, 7), FontSize = 14,
        };
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = question, Foreground = fg, FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 0, 8) });
        sp.Children.Add(box);
        sp.Children.Add(new TextBlock { Text = (note != null ? note + "  ·  " : "") + "Enter: keep · Esc: cancel", Foreground = muted, FontSize = 11, Margin = new Thickness(2, 7, 0, 0), TextWrapping = TextWrapping.Wrap });
        var w = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, Topmost = true, Width = 380, SizeToContent = SizeToContent.Height, Owner = owner,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            Content = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xF4, 0x1C, 0x1E, 0x28)), CornerRadius = new CornerRadius(12),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0x5C, 0xE1, 0xFF)), BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(10),
                Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.5 }, Child = sp,
            },
        };
        string? result = null;
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { result = box.Text.Trim(); w.Close(); }
            else if (e.Key == Key.Escape) w.Close();
        };
        w.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        w.ShowDialog();
        return string.IsNullOrEmpty(result) ? null : result;
    }
}
