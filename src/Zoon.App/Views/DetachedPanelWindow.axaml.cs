using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Zoon.App.ViewModels;

namespace Zoon.App.Views;

public partial class DetachedPanelWindow : Window
{
    private readonly Action<WorkspacePanelId>? _onReturnRequested;
    private bool _isDetachingProgrammatically;

    public WorkspacePanelId PanelId { get; }

    public DetachedPanelWindow()
    {
        InitializeComponent();
        ApplyTextRendering();
    }

    public DetachedPanelWindow(
        WorkspacePanelId panelId,
        MainWindowViewModel viewModel,
        Control panelControl,
        Action<WorkspacePanelId> onReturnRequested,
        EventHandler<KeyEventArgs>? sharedKeyHandler = null)
    {
        PanelId = panelId;
        _onReturnRequested = onReturnRequested;
        DataContext = viewModel;

        InitializeComponent();
        ApplyTextRendering();

        var label = MainWindowViewModel.GetPanelDisplayTitle(panelId);
        Title = $"Zoon IDE — {label}";
        PanelTitleText.Text = $"ZOON · {label}";
        PanelContainer.Child = panelControl;

        if (sharedKeyHandler is not null)
        {
            KeyDown += sharedKeyHandler;
        }
    }

    private void ApplyTextRendering()
    {
        TextOptions.SetTextOptions(this, new TextOptions
        {
            TextRenderingMode = TextRenderingMode.Antialias
        });
    }

    public Control? ReleasePanelControl()
    {
        _isDetachingProgrammatically = true;
        var child = PanelContainer.Child;
        PanelContainer.Child = null;
        return child;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        if (!_isDetachingProgrammatically)
        {
            _isDetachingProgrammatically = true;
            PanelContainer.Child = null;
            _onReturnRequested?.Invoke(PanelId);
        }
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.Source is not Button)
        {
            if (e.ClickCount == 2)
            {
                ToggleMaximize();
            }
            else
            {
                BeginMoveDrag(e);
            }
        }
    }

    private void OnDockBackClick(object? sender, RoutedEventArgs e) => Close();

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object? sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }
}
