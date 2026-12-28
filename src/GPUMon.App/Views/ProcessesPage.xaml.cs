using GPUMon.App.Services;
using GPUMon.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace GPUMon.App.Views;

public sealed partial class ProcessesPage : Page
{
    public ProcessesViewModel ViewModel { get; }

    public ProcessesPage(MonitorSession session)
    {
        ViewModel = new ProcessesViewModel(session);
        InitializeComponent();
    }

    public void Shutdown()
    {
        ViewModel.Dispose();
    }

    private void OnTableViewportChanged(object sender, SizeChangedEventArgs e)
    {
        // Don't let a long process name resize the columns when sorting or filtering.
        Table.Width = Math.Max(Table.MinWidth, e.NewSize.Width);
    }

    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            ViewModel.SearchText = sender.Text;
    }

    private void OnRowDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ProcessRowItemViewModel row })
            row.ToggleExpandCommand.Execute(null);
    }

    private void OnTogglePauseAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        ViewModel.TogglePauseCommand.Execute(null);
        args.Handled = true;
    }

    private void OnFocusSearchAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        SearchBox.Focus(FocusState.Programmatic);
        args.Handled = true;
    }
}
