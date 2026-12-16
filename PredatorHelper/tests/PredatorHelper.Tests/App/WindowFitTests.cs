using System.Windows;
using PredatorHelper.App.Infrastructure;

namespace PredatorHelper.Tests.App;

/// <summary>Secondary windows shrink to fit small or highly scaled screens.</summary>
public sealed class WindowFitTests
{
    private static T OnSta<T>(Func<T> work)
    {
        T result = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = work();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
        {
            throw new InvalidOperationException("STA work failed", error);
        }

        return result;
    }

    [Theory]
    [InlineData(1707, 1019, 920, 840)]   // 2560 x 1600 at 150 %: fits as designed
    [InlineData(1536, 826, 920, 826)]    // 1920 x 1080 at 125 %: shorter
    [InlineData(1280, 680, 920, 680)]    // 1920 x 1080 at 150 %: shorter still
    [InlineData(700, 500, 780, 560)]     // tiny: stops at the minimum size
    public void FitToWorkArea_ShrinksOnlyWhatDoesntFit(double areaWidth, double areaHeight, double width, double height)
    {
        (double w, double h) = OnSta(() =>
        {
            var window = new Window { Width = 920, Height = 840, MinWidth = 780, MinHeight = 560 };
            WindowChromeHelper.FitToWorkArea(window, new Size(areaWidth, areaHeight));
            return (window.Width, window.Height);
        });

        Assert.Equal(width, w);
        Assert.Equal(height, h);
    }
}
