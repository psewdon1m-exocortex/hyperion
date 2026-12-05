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

namespace Neptune.Windows.Desktop;

internal sealed class CardRail : StackPanel
{
    private static readonly TimeSpan SettlingTime = TimeSpan.FromMilliseconds(260);
    private readonly ButtonBase[] cards;
    private readonly TranslateTransform[] translations;
    private readonly double[] offsets;
    private long motionStarted;
    private bool tracking;

    public CardRail(ButtonBase[] cards, double gap)
    {
        this.cards = cards;
        translations = new TranslateTransform[cards.Length];
        offsets = new double[cards.Length];
        Orientation = Orientation.Horizontal;

        for (int i = 0; i < cards.Length; i++)
        {
            var card = cards[i];
            card.Margin = new Thickness(0, 0, i == cards.Length - 1 ? 0 : gap, 0);
            Children.Add(card);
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

    internal void SpaceCards()
    {
        double position = 0;
        double previousExtra = 0;
        double totalExtra = 0;
        double weightedCenter = 0;
        for (int i = 0; i < cards.Length; i++)
        {
            var card = cards[i];
            if (card.Template?.FindName("Card", card) is not Border { RenderTransform: ScaleTransform scale } ||
                card.Template.FindName("CardOffset", card) is not FrameworkElement target ||
                target.RenderTransform is not TranslateTransform translation)
                return;
            if (translation.IsFrozen)
            {
                translation = translation.Clone();
                target.RenderTransform = translation;
            }

            // Reserve each card's expansion on both sides, without moving its hit target.
            double extra = Math.Max(0, card.ActualWidth * (scale.ScaleX - 1) / 2);
            if (i > 0) position += previousExtra + extra;
            offsets[i] = position;
            translations[i] = translation;
            totalExtra += extra;
            weightedCenter += position * extra;
            previousExtra = extra;
        }

        // Center the spread around the expanding cards, including overlapping transitions.
        double anchor = totalExtra > 0 ? weightedCenter / totalExtra : 0;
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
