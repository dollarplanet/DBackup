using Avalonia;
using Avalonia.Controls;
using BackupManager.Infrastructure;
using BackupManager.Presentation;

namespace BackupManager.App.Views;

public partial class MainWindow : Window
{
    private bool _allowClose;
    private bool _trayModeActive;
    private bool _startMaximized;
    private Size _lastNormalSize;
    private Action<WindowPlacement>? _savePlacement;
    private MainViewModel? _viewModel;

    public MainWindow()
    {
        InitializeComponent();
        _lastNormalSize = new Size(Width, Height);
        SizeChanged += OnWindowSizeChanged;
    }

    public void BindViewModel(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        viewModel.CloseWindowRequested += OnCloseRequested;
    }

    public void SetTrayMode(bool enabled)
    {
        _trayModeActive = enabled;
    }

    public void CloseForExit()
    {
        _allowClose = true;
        Close();
    }

    public void InitializeWindowPlacement(WindowPlacement? placement, Action<WindowPlacement> savePlacement)
    {
        _savePlacement = savePlacement;
        if (placement is null)
        {
            _lastNormalSize = new Size(Width, Height);
            return;
        }

        var width = Math.Max(MinWidth, placement.Width);
        var height = Math.Max(MinHeight, placement.Height);
        if (TryGetPrimaryWorkingArea(out var workArea))
        {
            width = Math.Min(width, Math.Max(MinWidth, workArea.Width));
            height = Math.Min(height, Math.Max(MinHeight, workArea.Height));
        }

        Width = width;
        Height = height;
        _lastNormalSize = new Size(width, height);
        _startMaximized = placement.IsMaximized;
        if (_startMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        if (_startMaximized)
        {
            WindowState = WindowState.Maximized;
        }

        base.OnOpened(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _savePlacement?.Invoke(
            new WindowPlacement(_lastNormalSize.Width, _lastNormalSize.Height, WindowState == WindowState.Maximized));
        base.OnClosed(e);
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (WindowState == WindowState.Normal && e.NewSize.Width > 0 && e.NewSize.Height > 0)
        {
            _lastNormalSize = e.NewSize;
        }
    }

    private bool TryGetPrimaryWorkingArea(out Size workArea)
    {
        workArea = default;
        try
        {
            var screen = Screens.Primary;
            if (screen is null || screen.Scaling <= 0)
            {
                return false;
            }

            workArea = new Size(screen.WorkingArea.Width / screen.Scaling, screen.WorkingArea.Height / screen.Scaling);
            return workArea.Width > 0 && workArea.Height > 0;
        }
        catch
        {
            return false;
        }
    }

    private void OnCloseRequested() => CloseForExit();

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_allowClose && _trayModeActive)
        {
            e.Cancel = true;
            _savePlacement?.Invoke(
                new WindowPlacement(_lastNormalSize.Width, _lastNormalSize.Height, WindowState == WindowState.Maximized));
            Hide();
            return;
        }

        if (!_allowClose && _viewModel is not null && _viewModel.HasActiveBackups)
        {
            e.Cancel = true;
            _viewModel.HandleCloseRequest();
            return;
        }

        base.OnClosing(e);
    }
}
