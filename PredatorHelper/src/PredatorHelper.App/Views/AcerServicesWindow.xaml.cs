using System.Windows;
using PredatorHelper.App.ViewModels;

namespace PredatorHelper.App.Views;

public partial class AcerServicesWindow : Window
{
    private readonly AcerServicesViewModel _viewModel;

    public AcerServicesWindow(AcerServicesViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = viewModel;
        Closed += (_, _) => _viewModel.Dispose();
    }
}
