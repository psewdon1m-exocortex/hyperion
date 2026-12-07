using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using Clipboard = System.Windows.Clipboard;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Control = System.Windows.Controls.Control;
using Label = System.Windows.Controls.Label;
using ListBox = System.Windows.Controls.ListBox;
using Panel = System.Windows.Controls.Panel;
using TextBox = System.Windows.Controls.TextBox;
using RichTextBox = System.Windows.Controls.RichTextBox;
using ProgressBar = System.Windows.Controls.ProgressBar;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using FontFamily = System.Windows.Media.FontFamily;
using Path = System.Windows.Shapes.Path;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using Image = System.Windows.Controls.Image;
using Brushes = System.Windows.Media.Brushes;
using Binding = System.Windows.Data.Binding;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using System;
using System.Windows.Media;

namespace Hyperion.Windows.Desktop;

internal static class Typography
{
    private static readonly Uri App = new("pack://application:,,,/Hyperion.Windows;component/");

    public static readonly FontFamily Interface = new(App, "./Assets/Fonts/Inter/#Inter, Segoe UI");
    public static readonly FontFamily Display = new(App, "./Assets/Fonts/ArchivoBlack/#Archivo Black, Segoe UI");
    public static readonly FontFamily Editorial = new(App, "./Assets/Fonts/InstrumentSerif/#Instrument Serif, Georgia");
    public static readonly FontFamily Technical = new(App, "./Assets/Fonts/IBMPlexMono/#IBM Plex Mono, Consolas");
}
