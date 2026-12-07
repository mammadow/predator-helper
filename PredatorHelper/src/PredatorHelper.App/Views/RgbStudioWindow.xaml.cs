using System.Windows;
using PredatorHelper.App.ViewModels;

namespace PredatorHelper.App.Views;

public partial class RgbStudioWindow : Window
{
    private readonly RgbStudioViewModel _viewModel;

    public RgbStudioWindow(RgbStudioViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = viewModel;
        Closed += (_, _) => _viewModel.Dispose();
    }
}
