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
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Hyperion.Windows.Desktop;

internal sealed partial class DesktopWindow
{
    private static Viewbox SolarSystemArtwork()
    {
        const double width = 544;
        const double height = 300;
        const double projectedDepth = .52;
        var center = new Point(271, height / 2);
        var tilt = new RotateTransform(-11, center.X, center.Y);
        var orbitSizes = new (double Radius, double Angle, double Body)[]
        {
            (44, 192, 4.4), (66, 32, 6.8), (91, 300, 7.9), (117, 136, 6.1),
            (151, 201, 18.3), (182, 18, 13.2), (211, 74, 9.3), (242, 158, 9.8)
        };
        var bodies = orbitSizes.Select(orbit =>
        {
            var angle = orbit.Angle * Math.PI / 180;
            var position = new Point(center.X + orbit.Radius * Math.Cos(angle),
                center.Y + orbit.Radius * projectedDepth * Math.Sin(angle));
            return (Center: tilt.Transform(position), Radius: orbit.Body);
        }).ToArray();

        var art = new Canvas { Width = width, Height = height };
        var space = new RectangleGeometry(new Rect(0, 0, width, height));
        var silhouettes = new GeometryGroup { FillRule = FillRule.Nonzero };
        silhouettes.Children.Add(new EllipseGeometry(center, 29, 29));
        foreach (var body in bodies)
            silhouettes.Children.Add(new EllipseGeometry(body.Center, body.Radius + 1.6, body.Radius + 1.6));
        var orbits = new Canvas
        {
            Width = width, Height = height,
            Clip = new CombinedGeometry(GeometryCombineMode.Exclude, space, silhouettes)
        };
        for (int i = 0; i < orbitSizes.Length; i++)
        {
            double radius = orbitSizes[i].Radius;
            Wire(orbits, new EllipseGeometry(center, radius, radius * projectedDepth, tilt), i == 7 ? .9 : .75, i == 7 ? .46 : .36);
        }
        art.Children.Add(orbits);
        Globe(center, 27.5, -13);

        for (int i = 0; i < bodies.Length; i++)
        {
            var body = bodies[i];
            if (i == 5) Rings(body.Center, body.Radius);
            Globe(body.Center, body.Radius, i == 4 ? -9 : -22);
        }
        return new Viewbox
        {
            Name = "SolarSystemArtwork", Height = height, Child = art,
            Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
            IsHitTestVisible = false
        };

        void Globe(Point point, double radius, double angle)
        {
            Wire(art, new EllipseGeometry(point, radius, radius), radius >= 18 ? 1.24 : 1.05, 1);
            var mesh = new GeometryGroup { Transform = new RotateTransform(angle, point.X, point.Y) };
            mesh.Children.Add(new EllipseGeometry(point, radius * .42, radius));
            mesh.Children.Add(new EllipseGeometry(point, radius, radius * .27));
            if (radius >= 8)
            {
                mesh.Children.Add(new EllipseGeometry(point, radius * .76, radius));
                mesh.Children.Add(new EllipseGeometry(point, radius, radius * .58));
            }
            if (radius >= 18)
            {
                mesh.Children.Add(new LineGeometry(new Point(point.X, point.Y - radius), new Point(point.X, point.Y + radius)));
                mesh.Children.Add(new EllipseGeometry(point, radius, radius * .84));
            }
            Wire(art, mesh, radius >= 18 ? .74 : .57, .79);
        }

        void Rings(Point point, double radius)
        {
            var annulus = new Canvas
            {
                Width = width, Height = height,
                Clip = new CombinedGeometry(GeometryCombineMode.Exclude, space, new EllipseGeometry(point, radius, radius))
            };
            var rotation = new RotateTransform(-24, point.X, point.Y);
            foreach (var ratio in new[] { 1.44, 1.64, 1.87 })
                Wire(annulus, new EllipseGeometry(point, radius * ratio, radius * ratio * .31, rotation), .74, .86);
            art.Children.Add(annulus);
        }

        static void Wire(Canvas target, Geometry geometry, double weight, double opacity)
        {
            var line = new Path { Data = geometry, StrokeThickness = weight, Opacity = opacity };
            Paint(line, Shape.StrokeProperty, "Accent");
            target.Children.Add(line);
        }
    }
}
