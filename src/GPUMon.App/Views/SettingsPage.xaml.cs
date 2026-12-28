using GPUMon.App.Services;
using GPUMon.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace GPUMon.App.Views;

public sealed partial class SettingsPage : Page
{
    public SettingsViewModel ViewModel { get; }

    public SettingsPage(
        MonitorSession session,
        Action<ElementTheme> applyTheme,
        Action<bool> applyAlwaysOnTop)
    {
        ViewModel = new SettingsViewModel(session, applyTheme, applyAlwaysOnTop);
        InitializeComponent();
    }

    public void Shutdown()
    {
        ViewModel.Dispose();
    }
}
