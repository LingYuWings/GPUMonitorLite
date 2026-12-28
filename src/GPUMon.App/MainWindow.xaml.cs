using GPUMon.App.Services;
using GPUMon.App.Views;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;

namespace GPUMon.App;

public sealed partial class MainWindow : Window
{
    private readonly MonitorSession session;
    private PerformancePage? performancePage;
    private ProcessesPage? processesPage;
    private SettingsPage? settingsPage;
    private Page? activePage;
    private bool shutdownDone;

    public MainWindow()
    {
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop();

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);
            UpdateTitleBarColors(RootShell.ActualTheme);
        }

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 760;
            presenter.PreferredMinimumHeight = 540;
        }

        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        AppWindow.Resize(new SizeInt32(Math.Min(1320, area.Width), Math.Min(880, area.Height)));

        session = new MonitorSession(DispatcherQueue);
        bool startWithProcesses = Environment.GetCommandLineArgs().Contains("--processes", StringComparer.OrdinalIgnoreCase);
        ShowMonitorPage(startWithProcesses);
        ShellNav.SelectedItem = startWithProcesses ? ProcessesNavItem : PerformanceNavItem;
        Closed += OnWindowClosed;
        session.Start();
    }

    public void EmergencyShutdown()
    {
        if (shutdownDone) return;
        shutdownDone = true;
        session.Dispose();
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.IsSettingsSelected)
        {
            ShowPage(settingsPage ??= new SettingsPage(session, ApplyTheme, ApplyAlwaysOnTop));
            return;
        }

        string? tag = (args.SelectedItem as NavigationViewItem)?.Tag as string;
        ShowMonitorPage(tag == "processes");
    }

    private void ShowMonitorPage(bool processes) =>
        ShowPage(processes ? (processesPage ??= new ProcessesPage(session))
                           : (performancePage ??= new PerformancePage(session)));

    private void OnSelectPerformanceAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        ShellNav.SelectedItem = PerformanceNavItem;
        args.Handled = true;
    }

    private void OnSelectProcessesAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        ShellNav.SelectedItem = ProcessesNavItem;
        args.Handled = true;
    }

    private void OnSelectSettingsAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        ShellNav.SelectedItem = ShellNav.SettingsItem;
        args.Handled = true;
    }

    private void ShowPage(Page active)
    {
        if (activePage == active) return;
        if (activePage != null) activePage.Visibility = Visibility.Collapsed;
        activePage = active;
        if (!ContentHost.Children.Contains(active)) ContentHost.Children.Add(active);
        active.Visibility = Visibility.Visible;
        performancePage?.ViewModel.SetActive(active == performancePage);
        processesPage?.ViewModel.SetActive(active == processesPage);
        settingsPage?.ViewModel.SetActive(active == settingsPage);
    }

    private void ApplyTheme(ElementTheme theme)
    {
        RootShell.RequestedTheme = theme;
        UpdateTitleBarColors(RootShell.ActualTheme);
    }

    private void OnRootActualThemeChanged(FrameworkElement sender, object args)
    {
        UpdateTitleBarColors(sender.ActualTheme);
    }

    private void UpdateTitleBarColors(ElementTheme theme)
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        var titleBar = AppWindow.TitleBar;
        bool dark = theme == ElementTheme.Dark;

        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonForegroundColor = dark ? Colors.White : Color.FromArgb(255, 24, 24, 28);
        titleBar.ButtonInactiveForegroundColor = dark
            ? Color.FromArgb(160, 255, 255, 255)
            : Color.FromArgb(150, 24, 24, 28);
        titleBar.ButtonHoverBackgroundColor = dark
            ? Color.FromArgb(24, 255, 255, 255)
            : Color.FromArgb(16, 0, 0, 0);
        titleBar.ButtonHoverForegroundColor = titleBar.ButtonForegroundColor;
        titleBar.ButtonPressedBackgroundColor = dark
            ? Color.FromArgb(36, 255, 255, 255)
            : Color.FromArgb(26, 0, 0, 0);
    }

    private void ApplyAlwaysOnTop(bool alwaysOnTop)
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
            presenter.IsAlwaysOnTop = alwaysOnTop;
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (shutdownDone) return;
        shutdownDone = true;
        Closed -= OnWindowClosed;
        performancePage?.Shutdown();
        processesPage?.Shutdown();
        settingsPage?.Shutdown();
        session.Dispose();
    }
}
