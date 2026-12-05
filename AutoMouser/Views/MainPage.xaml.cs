using AutoMouser.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace AutoMouser.Views;

public sealed partial class MainPage : Page
{
    public MainViewModel ViewModel => App.ViewModel;

    public MainPage()
    {
        InitializeComponent();
        PageScroll.SizeChanged += (_, e) => PageRoot.MinHeight = Math.Max(0, e.NewSize.Height - 32);
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.ConsoleText))
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    LogScrollViewer.ChangeView(null, LogScrollViewer.ScrollableHeight, null, disableAnimation: true);
                });
            }
        };
    }
}
