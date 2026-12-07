using System.Windows;
using PredatorHelper.App.ViewModels;

namespace PredatorHelper.App.Views;

public partial class ScenariosWindow : Window
{
    private readonly ScenariosViewModel _viewModel;

    public ScenariosWindow(ScenariosViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = viewModel;
        Closed += (_, _) => _viewModel.Dispose();
    }
}
