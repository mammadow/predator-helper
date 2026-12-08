using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace PredatorHelper.App.Infrastructure;

/// <summary>
/// Attached behaviors for sliders that drive hardware:
/// <list type="bullet">
/// <item><c>CommitCommand</c> fires once when the user finishes a change (mouse release after a drag or click,
/// arrow/Page keys, or mouse wheel) instead of on every intermediate value, so the EC/WMI isn't flooded.</item>
/// <item><c>EnableMouseWheel</c> lets the wheel nudge the value by <see cref="RangeBase.SmallChange"/>.</item>
/// </list>
/// </summary>
public static class SliderBehaviors
{
    public static readonly DependencyProperty CommitCommandProperty = DependencyProperty.RegisterAttached(
        "CommitCommand",
        typeof(ICommand),
        typeof(SliderBehaviors),
        new PropertyMetadata(null, OnCommitCommandChanged));

    public static readonly DependencyProperty EnableMouseWheelProperty = DependencyProperty.RegisterAttached(
        "EnableMouseWheel",
        typeof(bool),
        typeof(SliderBehaviors),
        new PropertyMetadata(false, OnEnableMouseWheelChanged));

    private static readonly DependencyProperty WheelTimerProperty = DependencyProperty.RegisterAttached(
        "WheelTimer",
        typeof(DispatcherTimer),
        typeof(SliderBehaviors),
        new PropertyMetadata(null));

    public static ICommand? GetCommitCommand(DependencyObject obj) => (ICommand?)obj.GetValue(CommitCommandProperty);
    public static void SetCommitCommand(DependencyObject obj, ICommand? value) => obj.SetValue(CommitCommandProperty, value);

    public static bool GetEnableMouseWheel(DependencyObject obj) => (bool)obj.GetValue(EnableMouseWheelProperty);
    public static void SetEnableMouseWheel(DependencyObject obj, bool value) => obj.SetValue(EnableMouseWheelProperty, value);

    private static void OnCommitCommandChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Slider slider)
        {
            return;
        }

        slider.PreviewMouseLeftButtonUp -= OnPreviewMouseUp;
        slider.KeyUp -= OnKeyUp;

        if (e.NewValue is ICommand)
        {
            // Preview (tunneling) mouse-up reaches the Slider even when the Thumb/Track handle the
            // bubbling event, so this single hook covers thumb drags (with capture) and track clicks.
            slider.PreviewMouseLeftButtonUp += OnPreviewMouseUp;
            slider.KeyUp += OnKeyUp;
        }
    }

    private static void OnEnableMouseWheelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Slider slider)
        {
            return;
        }

        slider.PreviewMouseWheel -= OnPreviewMouseWheel;
        if (e.NewValue is true)
        {
            slider.PreviewMouseWheel += OnPreviewMouseWheel;
        }
    }

    private static void OnPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is Slider slider)
        {
            // Let the Track finish moving the value (click-to-point) before committing.
            slider.Dispatcher.BeginInvoke(() => Commit(slider), DispatcherPriority.Input);
        }
    }

    private static void OnKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)
        {
            Commit(sender as Slider);
        }
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not Slider slider || !slider.IsEnabled)
        {
            return;
        }

        double step = slider.SmallChange > 0 ? slider.SmallChange : 1;
        double next = slider.Value + (e.Delta > 0 ? step : -step);
        slider.Value = Math.Clamp(next, slider.Minimum, slider.Maximum);
        e.Handled = true;

        // Debounce wheel bursts into one commit.
        if (slider.GetValue(WheelTimerProperty) is not DispatcherTimer timer)
        {
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                Commit(slider);
            };
            slider.SetValue(WheelTimerProperty, timer);
        }

        timer.Stop();
        timer.Start();
    }

    private static void Commit(Slider? slider)
    {
        if (slider is null)
        {
            return;
        }

        ICommand? command = GetCommitCommand(slider);
        if (command is not null && command.CanExecute(slider.Value))
        {
            command.Execute(slider.Value);
        }
    }
}
