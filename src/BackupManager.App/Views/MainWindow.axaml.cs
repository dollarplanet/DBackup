using Avalonia.Controls;
using BackupManager.Presentation;

namespace BackupManager.App.Views;

public partial class MainWindow : Window
{
    private bool _allowClose;
    private MainViewModel? _viewModel;

    public MainWindow()
    {
        InitializeComponent();
    }

    public void BindViewModel(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        viewModel.CloseWindowRequested += OnCloseRequested;
    }

    private void OnCloseRequested()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_allowClose && _viewModel is not null && _viewModel.HasActiveBackups)
        {
            e.Cancel = true;
            _viewModel.HandleCloseRequest();
            return;
        }

        base.OnClosing(e);
    }
}
