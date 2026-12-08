using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.ViewModels;
using PredatorHelper.Core.Config;

namespace PredatorHelper.App.Views;

public partial class FansGpuWindow : Window
{
    private static readonly Brush GridBrush = CreateFrozenBrush(Color.FromArgb(45, 148, 163, 184));
    private static readonly Brush CurveStrokeBrush = CreateFrozenBrush(Color.FromRgb(0x00, 0xAE, 0xC7));
    private static readonly Brush LiveTempLineBrush = CreateFrozenBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
    private static readonly Brush AxisLabelBrush = CreateFrozenBrush(Color.FromRgb(0x64, 0x74, 0x8B));
    private static readonly Brush CurveFillBrush = CreateFrozenBrush(Color.FromArgb(0x26, 0x00, 0xAE, 0xC7));
    private static readonly Brush ThumbFillBrush = CreateFrozenBrush(Color.FromRgb(0xF8, 0xFA, 0xFC));
    private static readonly DoubleCollection LiveDashPattern = CreateFrozenDashPattern();

    private readonly FansGpuViewModel _viewModel;
    private readonly CanvasVisualState _cpuVisual;
    private readonly CanvasVisualState _gpuVisual;
    private int _dragIndex = -1;
    private bool _dragCpu;

    public FansGpuWindow(FansGpuViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = viewModel;

        _cpuVisual = new CanvasVisualState(CpuCurveCanvas, isCpu: true, this);
        _gpuVisual = new CanvasVisualState(GpuCurveCanvas, isCpu: false, this);

        _viewModel.CurvesChanged += RedrawAll;
        Loaded += (_, _) => RedrawAll();
        Closed += (_, _) => _viewModel.CurvesChanged -= RedrawAll;

        // Dark title bar, Esc/Ctrl+S, unsaved-changes prompt on close, and view model disposal.
        WindowChromeHelper.AttachSecondaryWindow(this, viewModel);
    }

    private void OnCanvasSizeChanged(object sender, SizeChangedEventArgs e) => RedrawAll();

    private void RedrawAll()
    {
        _cpuVisual.Update(_viewModel.CpuPoints, _viewModel.LiveCpuTempC, rebuildThumbsIfCountDiffers: _dragIndex < 0);
        _gpuVisual.Update(_viewModel.GpuPoints, _viewModel.LiveGpuTempC, rebuildThumbsIfCountDiffers: _dragIndex < 0);
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static DoubleCollection CreateFrozenDashPattern()
    {
        var dc = new DoubleCollection([3, 3]);
        dc.Freeze();
        return dc;
    }

    private static TextBlock CreateAxisLabel(string text) => new()
    {
        Text = text,
        FontSize = 10,
        Foreground = AxisLabelBrush,
        IsHitTestVisible = false,
    };

    private sealed class CanvasVisualState
    {
        private readonly Canvas _canvas;
        private readonly bool _isCpu;
        private readonly FansGpuWindow _owner;
        private static readonly int[] SpeedTicks = [0, 25, 50, 75, 100];
        private static readonly int[] TempTicks = [30, 40, 50, 60, 70, 80, 90, 100];

        private readonly Line[] _gridLines = new Line[3];
        private readonly Line[] _tempGridLines = new Line[TempTicks.Length - 2];
        private readonly TextBlock[] _speedLabels = new TextBlock[SpeedTicks.Length];
        private readonly TextBlock[] _tempLabels = new TextBlock[TempTicks.Length];
        private readonly Line _liveTempLine;
        private readonly Polygon _fill;
        private readonly Polyline _polyline;
        private readonly List<Ellipse> _thumbs = [];

        public CanvasVisualState(Canvas canvas, bool isCpu, FansGpuWindow owner)
        {
            _canvas = canvas;
            _isCpu = isCpu;
            _owner = owner;

            for (int i = 0; i < _gridLines.Length; i++)
            {
                var gridLine = new Line { Stroke = GridBrush, StrokeThickness = 1 };
                _gridLines[i] = gridLine;
                _canvas.Children.Add(gridLine);
            }

            for (int i = 0; i < _tempGridLines.Length; i++)
            {
                var gridLine = new Line { Stroke = GridBrush, StrokeThickness = 1 };
                _tempGridLines[i] = gridLine;
                _canvas.Children.Add(gridLine);
            }

            for (int i = 0; i < SpeedTicks.Length; i++)
            {
                _speedLabels[i] = CreateAxisLabel($"{SpeedTicks[i]}%");
                _canvas.Children.Add(_speedLabels[i]);
            }

            for (int i = 0; i < TempTicks.Length; i++)
            {
                _tempLabels[i] = CreateAxisLabel($"{TempTicks[i]}°");
                _canvas.Children.Add(_tempLabels[i]);
            }

            _fill = new Polygon { Fill = CurveFillBrush, IsHitTestVisible = false };
            _canvas.Children.Add(_fill);

            _liveTempLine = new Line
            {
                Stroke = LiveTempLineBrush,
                StrokeDashArray = LiveDashPattern,
                StrokeThickness = 1.5,
                Visibility = Visibility.Collapsed,
            };
            _canvas.Children.Add(_liveTempLine);

            _polyline = new Polyline
            {
                Stroke = CurveStrokeBrush,
                StrokeThickness = 2.5,
            };
            _canvas.Children.Add(_polyline);
        }

        public void Update(IReadOnlyList<FanCurvePoint> points, int? liveTempC, bool rebuildThumbsIfCountDiffers)
        {
            double w = _canvas.ActualWidth;
            double h = _canvas.ActualHeight;
            if (w <= 4 || h <= 4)
            {
                return;
            }

            for (int i = 0; i < _gridLines.Length; i++)
            {
                double gy = h * (1.0 - ((25 * (i + 1)) / 100.0));
                _gridLines[i].X1 = 0;
                _gridLines[i].X2 = w;
                _gridLines[i].Y1 = gy;
                _gridLines[i].Y2 = gy;
            }

            for (int i = 0; i < _tempGridLines.Length; i++)
            {
                (double gx, _) = FanCurveEditorLogic.ToCanvasCoords(new FanCurvePoint(TempTicks[i + 1], 0), w, h);
                _tempGridLines[i].X1 = gx;
                _tempGridLines[i].X2 = gx;
                _tempGridLines[i].Y1 = 0;
                _tempGridLines[i].Y2 = h;
            }

            // Axis labels sit in the padding around the canvas (Canvas doesn't clip by default).
            for (int i = 0; i < SpeedTicks.Length; i++)
            {
                (_, double ly) = FanCurveEditorLogic.ToCanvasCoords(new FanCurvePoint(FanCurveEditorLogic.MinTempC, SpeedTicks[i]), w, h);
                Canvas.SetLeft(_speedLabels[i], -32);
                Canvas.SetTop(_speedLabels[i], ly - 7);
            }

            for (int i = 0; i < TempTicks.Length; i++)
            {
                (double lx, _) = FanCurveEditorLogic.ToCanvasCoords(new FanCurvePoint(TempTicks[i], 0), w, h);
                Canvas.SetLeft(_tempLabels[i], lx - 9);
                Canvas.SetTop(_tempLabels[i], h + 4);
            }

            if (liveTempC is int tempC)
            {
                (double tx, _) = FanCurveEditorLogic.ToCanvasCoords(new FanCurvePoint(tempC, 0), w, h);
                _liveTempLine.X1 = tx;
                _liveTempLine.X2 = tx;
                _liveTempLine.Y1 = 0;
                _liveTempLine.Y2 = h;
                _liveTempLine.Visibility = Visibility.Visible;
            }
            else
            {
                _liveTempLine.Visibility = Visibility.Collapsed;
            }

            var nextPolyPoints = new PointCollection(points.Count);
            for (int i = 0; i < points.Count; i++)
            {
                (double px, double py) = FanCurveEditorLogic.ToCanvasCoords(points[i], w, h);
                nextPolyPoints.Add(new Point(px, py));
            }
            _polyline.Points = nextPolyPoints;

            var fillPoints = new PointCollection(nextPolyPoints.Count + 2);
            if (nextPolyPoints.Count > 0)
            {
                fillPoints.Add(new Point(nextPolyPoints[0].X, h));
                foreach (Point p in nextPolyPoints)
                {
                    fillPoints.Add(p);
                }

                fillPoints.Add(new Point(nextPolyPoints[^1].X, h));
            }

            _fill.Points = fillPoints;

            if (rebuildThumbsIfCountDiffers && _thumbs.Count != points.Count)
            {
                foreach (Ellipse old in _thumbs)
                {
                    _canvas.Children.Remove(old);
                }
                _thumbs.Clear();

                for (int i = 0; i < points.Count; i++)
                {
                    int idx = i;
                    var thumb = new Ellipse
                    {
                        Width = 14,
                        Height = 14,
                        Fill = ThumbFillBrush,
                        Stroke = CurveStrokeBrush,
                        StrokeThickness = 2,
                        Cursor = Cursors.Hand,
                    };

                    thumb.MouseLeftButtonDown += (_, args) =>
                    {
                        _owner._dragIndex = idx;
                        _owner._dragCpu = _isCpu;
                        thumb.CaptureMouse();
                        args.Handled = true;
                    };
                    thumb.MouseMove += (_, args) =>
                    {
                        if (_owner._dragIndex == idx && _owner._dragCpu == _isCpu && args.LeftButton == MouseButtonState.Pressed)
                        {
                            double cw = _canvas.ActualWidth;
                            double ch = _canvas.ActualHeight;
                            if (cw > 4 && ch > 4)
                            {
                                Point pos = args.GetPosition(_canvas);
                                FanCurvePoint mapped = FanCurveEditorLogic.FromCanvasCoords(pos.X, pos.Y, cw, ch);
                                if (_isCpu)
                                {
                                    _owner._viewModel.MoveCpuPoint(idx, mapped.TempC, mapped.SpeedPercent);
                                }
                                else
                                {
                                    _owner._viewModel.MoveGpuPoint(idx, mapped.TempC, mapped.SpeedPercent);
                                }
                            }
                        }
                    };
                    thumb.MouseLeftButtonUp += (_, args) =>
                    {
                        if (_owner._dragIndex == idx && _owner._dragCpu == _isCpu)
                        {
                            _owner._dragIndex = -1;
                            thumb.ReleaseMouseCapture();
                            args.Handled = true;
                        }
                    };

                    _thumbs.Add(thumb);
                    _canvas.Children.Add(thumb);
                }
            }

            int updateCount = Math.Min(_thumbs.Count, points.Count);
            for (int i = 0; i < updateCount; i++)
            {
                FanCurvePoint pt = points[i];
                (double px, double py) = FanCurveEditorLogic.ToCanvasCoords(pt, w, h);
                Ellipse thumb = _thumbs[i];
                Canvas.SetLeft(thumb, px - 7);
                Canvas.SetTop(thumb, py - 7);
                thumb.ToolTip = $"{pt.TempC} °C → {pt.SpeedPercent}% fan";
            }
        }
    }
}
