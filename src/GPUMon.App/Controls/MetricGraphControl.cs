using System.Numerics;
using GPUMon.Core;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.UI;

namespace GPUMon.App.Controls;

public sealed class MetricGraphControl : UserControl
{
    public static readonly DependencyProperty SeriesProperty = DependencyProperty.Register(
        nameof(Series),
        typeof(ChartSeries),
        typeof(MetricGraphControl),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    public static readonly DependencyProperty ShowGridProperty = DependencyProperty.Register(
        nameof(ShowGrid),
        typeof(bool),
        typeof(MetricGraphControl),
        new PropertyMetadata(true, OnVisualPropertyChanged));

    public static readonly DependencyProperty IsThumbnailProperty = DependencyProperty.Register(
        nameof(IsThumbnail),
        typeof(bool),
        typeof(MetricGraphControl),
        new PropertyMetadata(false, OnVisualPropertyChanged));

    public static readonly DependencyProperty IsOfflineProperty = DependencyProperty.Register(
        nameof(IsOffline),
        typeof(bool),
        typeof(MetricGraphControl),
        new PropertyMetadata(false, OnVisualPropertyChanged));

    public static readonly DependencyProperty AxisTopLabelProperty = DependencyProperty.Register(
        nameof(AxisTopLabel),
        typeof(string),
        typeof(MetricGraphControl),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    private CanvasControl? canvas;

    public ChartSeries? Series
    {
        get => (ChartSeries?)GetValue(SeriesProperty);
        set => SetValue(SeriesProperty, value);
    }

    public bool ShowGrid
    {
        get => (bool)GetValue(ShowGridProperty);
        set => SetValue(ShowGridProperty, value);
    }

    public bool IsThumbnail
    {
        get => (bool)GetValue(IsThumbnailProperty);
        set => SetValue(IsThumbnailProperty, value);
    }

    public bool IsOffline
    {
        get => (bool)GetValue(IsOfflineProperty);
        set => SetValue(IsOfflineProperty, value);
    }

    public string? AxisTopLabel
    {
        get => (string?)GetValue(AxisTopLabelProperty);
        set => SetValue(AxisTopLabelProperty, value);
    }

    public MetricGraphControl()
    {
        canvas = new CanvasControl();
        canvas.Draw += OnCanvasDraw;
        Content = canvas;
        ActualThemeChanged += OnActualThemeChanged;
    }

    public void ReleaseGraphicsResources()
    {
        ActualThemeChanged -= OnActualThemeChanged;
        if (canvas != null)
        {
            canvas.Draw -= OnCanvasDraw;
            canvas.RemoveFromVisualTree();
            canvas = null;
            Content = null;
        }
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MetricGraphControl control)
            control.canvas?.Invalidate();
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        canvas?.Invalidate();
    }

    private void OnCanvasDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        float width = (float)sender.ActualWidth;
        float height = (float)sender.ActualHeight;
        if (width <= 2 || height <= 2) return;

        bool dark = ActualTheme == ElementTheme.Dark;
        bool thumb = IsThumbnail;
        bool offline = IsOffline;

        // Task Manager GPU purple palette with refined Dark/Light contrast.
        Color bgColor = dark
            ? Color.FromArgb(255, 24, 24, 30)
            : Color.FromArgb(255, 252, 251, 255);
        Color borderColor = offline
            ? (dark ? Color.FromArgb(255, 160, 114, 64) : Color.FromArgb(255, 196, 134, 62))
            : (dark ? Color.FromArgb(255, 64, 58, 86) : Color.FromArgb(255, 206, 196, 232));
        Color gridColor = dark
            ? Color.FromArgb(255, 40, 37, 52)
            : Color.FromArgb(255, 236, 230, 248);
        Color strokeColor = dark
            ? Color.FromArgb(255, 188, 134, 255)
            : Color.FromArgb(255, 124, 58, 237);
        Color fillTopColor = dark
            ? Color.FromArgb(84, 188, 134, 255)
            : Color.FromArgb(62, 124, 58, 237);
        Color fillBottomColor = dark
            ? Color.FromArgb(14, 188, 134, 255)
            : Color.FromArgb(10, 124, 58, 237);
        Color labelColor = dark
            ? Color.FromArgb(165, 210, 204, 224)
            : Color.FromArgb(165, 82, 74, 104);

        var ds = args.DrawingSession;
        ds.Clear(bgColor);

        float pad = thumb ? 1.0f : 1.5f;
        float plotW = Math.Max(1f, width - pad * 2);
        float plotH = Math.Max(1f, height - pad * 2);
        float bottom = pad + plotH;

        // Fine 4 x 6 grid (25% vertical steps, 10s horizontal steps over 60s).
        if (ShowGrid && !thumb)
        {
            const int hDivs = 4;
            const int vDivs = 6;
            for (int i = 1; i < hDivs; i++)
            {
                float y = pad + plotH * i / hDivs;
                ds.DrawLine(pad, y, pad + plotW, y, gridColor, 1.0f);
            }
            for (int i = 1; i < vDivs; i++)
            {
                float x = pad + plotW * i / vDivs;
                ds.DrawLine(x, pad, x, bottom, gridColor, 1.0f);
            }
        }

        var series = Series;
        if (series != null && series.Segments.Count > 0)
        {
            float strokeWidth = thumb ? 1.3f : 1.7f;

            using var fillBrush = new CanvasLinearGradientBrush(sender, fillTopColor, fillBottomColor)
            {
                StartPoint = new Vector2(0, pad),
                EndPoint = new Vector2(0, bottom)
            };

            using var strokeStyle = new CanvasStrokeStyle
            {
                LineJoin = CanvasLineJoin.Round,
                StartCap = CanvasCapStyle.Round,
                EndCap = CanvasCapStyle.Round
            };

            Vector2? lastLivePoint = null;

            foreach (var segment in series.Segments)
            {
                if (segment.Count == 0) continue;

                if (segment.Count == 1)
                {
                    var pt = ToScreen(segment[0], pad, plotW, plotH);
                    ds.DrawLine(pt.X, bottom, pt.X, pt.Y, fillTopColor, strokeWidth);
                    ds.FillCircle(pt, thumb ? 1.5f : 2.3f, strokeColor);
                    lastLivePoint = pt;
                    continue;
                }

                // Vertical purple gradient fill under contiguous segment down to baseline.
                using (var fillBuilder = new CanvasPathBuilder(sender))
                {
                    var first = ToScreen(segment[0], pad, plotW, plotH);
                    fillBuilder.BeginFigure(first.X, bottom);
                    fillBuilder.AddLine(first);
                    for (int i = 1; i < segment.Count; i++)
                        fillBuilder.AddLine(ToScreen(segment[i], pad, plotW, plotH));
                    var last = ToScreen(segment[^1], pad, plotW, plotH);
                    fillBuilder.AddLine(last.X, bottom);
                    fillBuilder.EndFigure(CanvasFigureLoop.Closed);

                    using var fillGeometry = CanvasGeometry.CreatePath(fillBuilder);
                    ds.FillGeometry(fillGeometry, fillBrush);
                }

                // Crisp purple polyline on top.
                using (var lineBuilder = new CanvasPathBuilder(sender))
                {
                    var first = ToScreen(segment[0], pad, plotW, plotH);
                    lineBuilder.BeginFigure(first);
                    Vector2 latest = first;
                    for (int i = 1; i < segment.Count; i++)
                    {
                        latest = ToScreen(segment[i], pad, plotW, plotH);
                        lineBuilder.AddLine(latest);
                    }
                    lineBuilder.EndFigure(CanvasFigureLoop.Open);
                    lastLivePoint = latest;

                    using var lineGeometry = CanvasGeometry.CreatePath(lineBuilder);
                    ds.DrawGeometry(lineGeometry, strokeColor, strokeWidth, strokeStyle);
                }
            }

            // Subtle live head indicator at the latest point on main charts when online.
            if (!thumb && !offline && lastLivePoint is Vector2 head && head.X >= pad + plotW - 12f)
            {
                ds.FillCircle(head, 2.4f, strokeColor);
            }
        }

        // Subtle inset Y-axis upper bound label (e.g. "100%" or "16.0 GiB") in top-right corner.
        if (!thumb && !string.IsNullOrWhiteSpace(AxisTopLabel) && width >= 110 && height >= 48)
        {
            using var textFormat = new CanvasTextFormat
            {
                FontFamily = "Segoe UI",
                FontSize = 10.5f,
                HorizontalAlignment = CanvasHorizontalAlignment.Right,
                VerticalAlignment = CanvasVerticalAlignment.Top,
                WordWrapping = CanvasWordWrapping.NoWrap
            };
            ds.DrawText(
                AxisTopLabel,
                new Rect(pad + 4, pad + 2, Math.Max(1, plotW - 8), 18),
                labelColor,
                textFormat);
        }

        // Crisp 1px chart border.
        ds.DrawRectangle(
            new Rect(0.5, 0.5, Math.Max(0, width - 1), Math.Max(0, height - 1)),
            borderColor,
            1.0f);
    }

    private static Vector2 ToScreen(NormalizedPoint pt, float pad, float plotW, float plotH) =>
        new(pad + pt.X * plotW, pad + (1.0f - pt.Y) * plotH);
}
