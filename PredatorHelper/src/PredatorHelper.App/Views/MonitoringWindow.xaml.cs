using System.Windows;
using PredatorHelper.App.ViewModels;

namespace PredatorHelper.App.Views;

public partial class MonitoringWindow : Window
{
    private readonly MonitoringViewModel _viewModel;

    public MonitoringWindow(MonitoringViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = viewModel;
        Closed += (_, _) => _viewModel.Dispose();
    }
}
