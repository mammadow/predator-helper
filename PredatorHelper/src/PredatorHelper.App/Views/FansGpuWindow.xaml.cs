using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using PredatorHelper.App.ViewModels;
using PredatorHelper.Core.Config;

namespace PredatorHelper.App.Views;

public partial class FansGpuWindow : Window
{
    private readonly FansGpuViewModel _viewModel;
    private int _dragIndex = -1;
    private bool _dragCpu;

    public FansGpuWindow(FansGpuViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = viewModel;
        _viewModel.CurvesChanged += RedrawAll;
        Loaded += (_, _) => RedrawAll();
        Closed += (_, _) =>
        {
            _viewModel.CurvesChanged -= RedrawAll;
            _viewModel.Dispose();
        };
    }

    private void OnCanvasSizeChanged(object sender, SizeChangedEventArgs e) => RedrawAll();

    private void RedrawAll()
    {
        DrawCurve(CpuCurveCanvas, _viewModel.CpuPoints, _viewModel.LiveCpuTempC, isCpu: true);
        DrawCurve(GpuCurveCanvas, _viewModel.GpuPoints, _viewModel.LiveGpuTempC, isCpu: false);
    }

    private void DrawCurve(Canvas canvas, IReadOnlyList<FanCurvePoint> points, int? liveTempC, bool isCpu)
    {
        if (canvas.ActualWidth <= 4 || canvas.ActualHeight <= 4)
        {
            return;
        }

        double w = canvas.ActualWidth;
        double h = canvas.ActualHeight;
        canvas.Children.Clear();

        Brush gridBrush = new SolidColorBrush(Color.FromArgb(45, 148, 163, 184));
        for (int s = 25; s <= 75; s += 25)
        {
            double gy = h * (1.0 - (s / 100.0));
            canvas.Children.Add(new Line { X1 = 0, X2 = w, Y1 = gy, Y2 = gy, Stroke = gridBrush, StrokeThickness = 1 });
        }

        if (liveTempC is int tempC)
        {
            (double tx, _) = FanCurveEditorLogic.ToCanvasCoords(new FanCurvePoint(tempC, 0), w, h);
            canvas.Children.Add(new Line
            {
                X1 = tx,
                X2 = tx,
                Y1 = 0,
                Y2 = h,
                Stroke = Brushes.Orange,
                StrokeDashArray = [3, 3],
                StrokeThickness = 1.5,
            });
        }

        var poly = new Polyline
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0x00, 0xAE, 0xC7)),
            StrokeThickness = 2.5,
        };

        for (int i = 0; i < points.Count; i++)
        {
            (double px, double py) = FanCurveEditorLogic.ToCanvasCoords(points[i], w, h);
            poly.Points.Add(new Point(px, py));
        }

        canvas.Children.Add(poly);

        for (int i = 0; i < points.Count; i++)
        {
            int idx = i;
            FanCurvePoint pt = points[i];
            (double px, double py) = FanCurveEditorLogic.ToCanvasCoords(pt, w, h);
            var thumb = new Ellipse
            {
                Width = 12,
                Height = 12,
                Fill = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
                Stroke = new SolidColorBrush(Color.FromRgb(0x00, 0xAE, 0xC7)),
                StrokeThickness = 2,
                Cursor = Cursors.Hand,
                ToolTip = $"{pt.TempC} °C -> {pt.SpeedPercent}%",
            };
            Canvas.SetLeft(thumb, px - 6);
            Canvas.SetTop(thumb, py - 6);

            thumb.MouseLeftButtonDown += (_, args) =>
            {
                _dragIndex = idx;
                _dragCpu = isCpu;
                thumb.CaptureMouse();
                args.Handled = true;
            };
            thumb.MouseMove += (_, args) =>
            {
                if (_dragIndex == idx && _dragCpu == isCpu && args.LeftButton == MouseButtonState.Pressed)
                {
                    Point pos = args.GetPosition(canvas);
                    FanCurvePoint mapped = FanCurveEditorLogic.FromCanvasCoords(pos.X, pos.Y, w, h);
                    if (isCpu)
                    {
                        _viewModel.MoveCpuPoint(idx, mapped.TempC, mapped.SpeedPercent);
                    }
                    else
                    {
                        _viewModel.MoveGpuPoint(idx, mapped.TempC, mapped.SpeedPercent);
                    }
                }
            };
            thumb.MouseLeftButtonUp += (_, args) =>
            {
                if (_dragIndex == idx && _dragCpu == isCpu)
                {
                    _dragIndex = -1;
                    thumb.ReleaseMouseCapture();
                    args.Handled = true;
                }
            };

            canvas.Children.Add(thumb);
        }
    }
}
