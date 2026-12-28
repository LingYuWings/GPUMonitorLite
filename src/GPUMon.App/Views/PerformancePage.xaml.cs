using GPUMon.App.Controls;
using GPUMon.App.Services;
using GPUMon.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace GPUMon.App.Views;

public sealed partial class PerformancePage : Page
{
    public PerformanceViewModel ViewModel { get; }

    public PerformancePage(MonitorSession session)
    {
        ViewModel = new PerformanceViewModel(session);
        InitializeComponent();
    }

    public void Shutdown()
    {
        ReleaseGraphs(RootGrid);
        ViewModel.Dispose();
    }

    private void OnLayoutSizeChanged(object sender, SizeChangedEventArgs args)
    {
        bool wide = args.NewSize.Width >= 1040;
        DeviceSidebar.Visibility = WideDeviceTitle.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        CompactDevicePicker.Visibility = wide ? Visibility.Collapsed : Visibility.Visible;
        Charts.Height = Math.Clamp(args.NewSize.Height - 238, 286, 760);
    }

    private void OnTogglePauseAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        ViewModel.TogglePauseCommand.Execute(null);
        args.Handled = true;
    }

    private void OnNextDeviceAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        ViewModel.SelectNextDeviceCommand.Execute(null);
        args.Handled = true;
    }

    private void OnPreviousDeviceAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        ViewModel.SelectPreviousDeviceCommand.Execute(null);
        args.Handled = true;
    }

    private void OnRefreshTopologyAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        ViewModel.RefreshTopologyCommand.Execute(null);
        args.Handled = true;
    }

    private static void ReleaseGraphs(DependencyObject root)
    {
        if (root is MetricGraphControl graph)
        {
            graph.ReleaseGraphicsResources();
            return;
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
            ReleaseGraphs(VisualTreeHelper.GetChild(root, i));
    }
}
