using System.Windows;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.ViewModels;

namespace PredatorHelper.App.Views;

public partial class MonitoringWindow : Window
{
    public MonitoringWindow(MonitoringViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;

        // Dark title bar, Esc closes, Ctrl+S saves (editors), confirmations, and view model disposal.
        WindowChromeHelper.AttachSecondaryWindow(this, viewModel);
    }
}
