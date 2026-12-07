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
    private static readonly Brush GridBrush = CreateFrozenBrush(Color.FromArgb(45, 148, 163, 184));
    private static readonly Brush CurveStrokeBrush = CreateFrozenBrush(Color.FromRgb(0x00, 0xAE, 0xC7));
    private static readonly Brush LiveTempLineBrush = Brushes.Orange;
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
        Closed += (_, _) =>
        {
            _viewModel.CurvesChanged -= RedrawAll;
            _viewModel.Dispose();
        };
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

    private sealed class CanvasVisualState
    {
        private readonly Canvas _canvas;
        private readonly bool _isCpu;
        private readonly FansGpuWindow _owner;
        private readonly Line[] _gridLines = new Line[3];
        private readonly Line _liveTempLine;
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
                        Width = 12,
                        Height = 12,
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
                Canvas.SetLeft(thumb, px - 6);
                Canvas.SetTop(thumb, py - 6);
                thumb.ToolTip = $"{pt.TempC} °C -> {pt.SpeedPercent}%";
            }
        }
    }
}
