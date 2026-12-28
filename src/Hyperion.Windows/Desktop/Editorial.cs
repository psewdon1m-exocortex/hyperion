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
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Hyperion.Windows.Desktop;

internal sealed partial class DesktopWindow
{
    private static readonly Geometry EnableSyncGlyph = Geometry.Parse(
        "M 12,10 H 28 A 9,9 0 0 1 28,28 H 12 A 9,9 0 0 1 12,10 Z M 34,19 A 6,6 0 1 1 22,19 A 6,6 0 1 1 34,19 Z M 9,19 L 12,22 17,16");
    private static readonly Geometry DisableSyncGlyph = Geometry.Parse(
        "M 12,10 H 28 A 9,9 0 0 1 28,28 H 12 A 9,9 0 0 1 12,10 Z M 18,19 A 6,6 0 1 1 6,19 A 6,6 0 1 1 18,19 Z M 25,19 H 31");
    private static readonly Geometry RunSyncGlyph = CircularArrows();
    private static readonly Geometry StopSyncGlyph = Geometry.Parse("M 10,9 H 30 V 29 H 10 Z");
    private const string FolderOutline = "M 4,11 H 15 L 19,15 H 36 V 31 H 4 Z M 4,17 H 36 ";
    private static readonly Geometry FolderEnabledGlyph = Geometry.Parse(FolderOutline + "M 15,24 L 19,28 26,21");
    private static readonly Geometry FolderPausedGlyph = Geometry.Parse(FolderOutline + "M 15,24 H 25");
    private static readonly Geometry FolderExclusionsGlyph = Geometry.Parse("M 3,7 H 37 L 24,22 V 33 L 16,28 V 22 Z M 15,13 H 25");
    private static readonly Geometry FolderDelayGlyph = Geometry.Parse(
        "M 20,4 A 16,16 0 1 1 20,36 A 16,16 0 1 1 20,4 Z M 20,10 V 20 L 27,24");
    private static readonly Geometry FolderExactMirrorGlyph = Geometry.Parse(
        "M 3,8 H 15 V 32 H 3 Z M 25,8 H 37 V 32 H 25 Z M 7,16 H 11 M 7,22 H 11 M 29,16 H 33 M 29,22 H 33 M 18,17 H 22 M 18,21 H 22");
    private static readonly Geometry FolderRemoveGlyph = Geometry.Parse("M 6,10 H 34 M 15,10 V 5 H 25 V 10 M 9,10 L 11,34 H 29 L 31,10 M 16,15 L 17,28 M 24,15 L 23,28");

    private static Path ActionGlyph(Geometry data)
    {
        var path = new Path
        {
            Data = data, Width = 62, Height = 54, Stretch = Stretch.Uniform, StrokeThickness = 1.3,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round
        };
        BindCardInk(path);
        return path;
    }

    private static Viewbox Display(string label, double size, string color = "Ink")
    {
        var text = Text(label, size, color);
        text.FontFamily = Typography.Display;
        text.TextWrapping = TextWrapping.NoWrap;
        return new Viewbox
        {
            Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Left, Child = text
        };
    }

    private static TextBlock EditorialText(string label, double size = 22)
    {
        var text = Text(label, size);
        text.FontFamily = Typography.Editorial;
        return text;
    }

    private static Path NavigationIcon(View view)
    {
        Geometry outline = view switch
        {
            View.Overview => NestedRings(),
            View.Mirrors => Geometry.Parse("M 45,7 L 6,78 H 84 Z M 45,7 V 69 " +
                "M 6,78 L 45,22 84,78 M 6,78 L 45,35 84,78 M 6,78 L 45,47 84,78 " +
                "M 6,78 L 45,58 84,78 M 6,78 L 45,69 84,78"),
            View.Activity => OverlappingRings(),
            View.Settings => GearOutline(),
            _ => throw new ArgumentOutOfRangeException(nameof(view))
        };
        var path = new Path
        {
            Data = outline,
            Height = 76,
            Width = 74,
            Stretch = Stretch.Uniform,
            StrokeThickness = .95,
            StrokeLineJoin = PenLineJoin.Round
        };
        BindCardInk(path);
        return path;
    }

    private static void BindCardInk(Path path) => path.SetBinding(Shape.StrokeProperty, new Binding(nameof(Control.Foreground))
    {
        RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(ButtonBase), 1)
    });

    private static Geometry NestedRings()
    {
        var rings = new GeometryGroup();
        foreach (var radius in new[] { 36, 30, 23, 15 })
            rings.Children.Add(new EllipseGeometry(new Point(45, 81 - radius), radius, radius));
        rings.Children.Add(Geometry.Parse("M 43,16 H 47 M 43,29 H 47 M 45,27 V 31 " +
            "M 43,42 H 47 M 43,60 H 47 M 45,58 V 62"));
        return rings;
    }

    private static Geometry OverlappingRings()
    {
        var rings = new GeometryGroup();
        rings.Children.Add(new EllipseGeometry(new Point(45, 30), 25, 25));
        rings.Children.Add(new EllipseGeometry(new Point(30, 56), 25, 25));
        rings.Children.Add(new EllipseGeometry(new Point(60, 56), 25, 25));
        rings.Children.Add(Geometry.Parse("M 40,43 L 44,39 M 38,48 L 47,39 M 37,52 L 50,39 " +
            "M 40,53 L 51,42 M 44,54 L 52,46 M 48,54 L 53,49"));
        return rings;
    }

    private static Geometry CircularArrows()
    {
        var center = new Point(20, 20);
        const double radius = 14;
        double end = -196 * Math.PI / 180;
        var tip = center + new Vector(radius * Math.Cos(end), radius * Math.Sin(end));
        var tangent = new Vector(Math.Sin(end), -Math.Cos(end));
        var normal = new Vector(-tangent.Y, tangent.X);
        var arrow = new StreamGeometry();
        using (var stroke = arrow.Open())
        {
            double start = -34 * Math.PI / 180;
            stroke.BeginFigure(center + new Vector(radius * Math.Cos(start), radius * Math.Sin(start)), false, false);
            stroke.ArcTo(tip, new Size(radius, radius), 0, false, SweepDirection.Counterclockwise, true, false);
            var basePoint = tip - tangent * 5;
            stroke.BeginFigure(basePoint + normal * 3.5, false, false);
            stroke.LineTo(tip, true, false);
            stroke.LineTo(basePoint - normal * 3.5, true, false);
        }
        var opposite = arrow.Clone();
        opposite.Transform = new RotateTransform(180, center.X, center.Y);
        var pair = new GeometryGroup();
        pair.Children.Add(arrow);
        pair.Children.Add(opposite);
        pair.Freeze();
        return pair;
    }

    private static Geometry GearOutline()
    {
        const int teeth = 10;
        var center = new Point(40, 40);
        var outline = new StreamGeometry();
        using (var stroke = outline.Open())
        {
            stroke.BeginFigure(PointOnTooth(0, 26), false, true);
            for (int tooth = 0; tooth < teeth; tooth++)
            {
                stroke.LineTo(PointOnTooth(tooth + .19, 26), true, false);
                stroke.LineTo(PointOnTooth(tooth + .28, 34), true, false);
                stroke.LineTo(PointOnTooth(tooth + .72, 34), true, false);
                stroke.LineTo(PointOnTooth(tooth + .81, 26), true, false);
                stroke.LineTo(PointOnTooth(tooth + 1, 26), true, false);
            }
        }
        var gear = new GeometryGroup();
        gear.Children.Add(outline);
        gear.Children.Add(new EllipseGeometry(center, 19, 19));
        gear.Children.Add(new EllipseGeometry(center, 10, 10));
        return gear;

        Point PointOnTooth(double tooth, double radius)
        {
            var angle = (tooth - .5) * (2 * Math.PI / teeth) - Math.PI / 2;
            return center + new Vector(radius * Math.Cos(angle), radius * Math.Sin(angle));
        }
    }
}
