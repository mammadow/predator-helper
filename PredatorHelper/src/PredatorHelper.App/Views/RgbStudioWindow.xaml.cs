using System.Windows;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.ViewModels;

namespace PredatorHelper.App.Views;

public partial class RgbStudioWindow : Window
{
    public RgbStudioWindow(RgbStudioViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;

        // Dark title bar, Esc closes, Ctrl+S saves (editors), confirmations, and view model disposal.
        WindowChromeHelper.AttachSecondaryWindow(this, viewModel);
    }
}
