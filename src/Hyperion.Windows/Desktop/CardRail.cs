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
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Hyperion.Windows.Desktop;

internal sealed class CardRail : StackPanel
{
    private static readonly TimeSpan SettlingTime = TimeSpan.FromMilliseconds(260);
    private readonly ButtonBase[] cards;
    private readonly Viewbox[]? squareSlots;
    private readonly double gap;
    private readonly TranslateTransform[] translations;
    private readonly double[] offsets;
    private long motionStarted;
    private bool tracking;

    public CardRail(ButtonBase[] cards, double gap, bool fitSquares = false)
    {
        this.cards = cards;
        this.gap = gap;
        squareSlots = fitSquares ? new Viewbox[cards.Length] : null;
        translations = new TranslateTransform[cards.Length];
        offsets = new double[cards.Length];
        Orientation = Orientation.Horizontal;

        for (int i = 0; i < cards.Length; i++)
        {
            var card = cards[i];
            var margin = new Thickness(0, 0, i == cards.Length - 1 ? 0 : gap, 0);
            if (squareSlots is not null)
            {
                var slot = new Viewbox { Child = card, Margin = margin, Stretch = Stretch.Uniform };
                squareSlots[i] = slot;
                Children.Add(slot);
            }
            else
            {
                card.Margin = margin;
                Children.Add(card);
            }
            card.MouseEnter += (_, _) => TrackMotion();
            card.MouseLeave += (_, _) => TrackMotion();
            card.PreviewMouseLeftButtonDown += (_, _) => TrackMotion();
            card.PreviewMouseLeftButtonUp += (_, _) => TrackMotion();
            card.PreviewKeyDown += (_, _) => TrackMotion();
            card.PreviewKeyUp += (_, _) => TrackMotion();
            card.IsEnabledChanged += (_, _) => TrackMotion();
        }
        Loaded += (_, _) => SpaceCards();
        Unloaded += (_, _) => StopTracking();
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (squareSlots is { Length: > 0 } && double.IsFinite(constraint.Width))
        {
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            var availablePerSlot = (constraint.Width - gap * (squareSlots.Length - 1)) / squareSlots.Length;
            var size = Math.Max(0, Math.Floor(availablePerSlot * dpi) / dpi);
            foreach (var slot in squareSlots)
                slot.Width = slot.Height = size;
        }
        return base.MeasureOverride(constraint);
    }

    internal void SpaceCards()
    {
        double position = 0;
        double previousExtra = 0;
        double firstExtra = 0;
        double totalExtra = 0;
        double weightedCenter = 0;
        for (int i = 0; i < cards.Length; i++)
        {
            var card = cards[i];
            if (card.Template?.FindName("Card", card) is not Border { RenderTransform: ScaleTransform scale } ||
                card.Template.FindName("CardOffset", card) is not FrameworkElement target ||
                target.RenderTransform is not TransformGroup transforms)
                return;
            if (transforms.IsFrozen)
            {
                transforms = transforms.Clone();
                target.RenderTransform = transforms;
            }
            if (transforms.Children is not [ScaleTransform heightFit, TranslateTransform translation]) return;

            // Reserve each card's expansion on both sides, without moving its hit target.
            double extra = Math.Max(0, card.ActualWidth * (scale.ScaleX - 1) / 2);
            if (i > 0) position += previousExtra + extra;
            else firstExtra = extra;
            offsets[i] = position;
            translations[i] = translation;
            totalExtra += extra;
            weightedCenter += position * extra;
            previousExtra = extra;

            // Two adjacent folder rows share the vertical gap during overlapping transitions.
            if (squareSlots is not null && squareSlots[i].ActualHeight > 0)
            {
                var maxHeightScale = 1 + gap / (2 * squareSlots[i].ActualHeight);
                heightFit.ScaleY = scale.ScaleY > maxHeightScale ? maxHeightScale / scale.ScaleY : 1;
            }
        }

        // Keep the folder summary clear; the Overview rails can expand around their center.
        double anchor = squareSlots is not null ? -firstExtra : totalExtra > 0 ? weightedCenter / totalExtra : 0;
        for (int i = 0; i < cards.Length; i++)
            translations[i].X = offsets[i] - anchor;
    }

    private void TrackMotion()
    {
        motionStarted = Stopwatch.GetTimestamp();
        if (tracking || !IsLoaded) return;
        CompositionTarget.Rendering += OnRendering;
        tracking = true;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        SpaceCards();
        if (Stopwatch.GetElapsedTime(motionStarted) >= SettlingTime) StopTracking();
    }

    private void StopTracking()
    {
        if (!tracking) return;
        CompositionTarget.Rendering -= OnRendering;
        tracking = false;
    }
}
