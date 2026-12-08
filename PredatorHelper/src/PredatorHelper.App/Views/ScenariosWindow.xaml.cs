using System.Windows;
using Microsoft.Win32;
using PredatorHelper.App.Infrastructure;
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

        // Dark title bar, Esc closes, Ctrl+S saves, delete confirmation, unsaved-changes prompt, disposal.
        WindowChromeHelper.AttachSecondaryWindow(this, viewModel);
    }

    private void OnExecutableDropDownOpened(object? sender, EventArgs e) =>
        _viewModel.RefreshRunningAppsCommand.Execute(null);

    private void OnBrowseExecutableClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Pick a game or program",
            Filter = "Programs (*.exe)|*.exe",
            CheckFileExists = true,
            Multiselect = true,
        };

        if (dialog.ShowDialog(this) == true)
        {
            foreach (string path in dialog.FileNames)
            {
                _viewModel.AddExecutableFromPath(path);
            }
        }
    }
}
