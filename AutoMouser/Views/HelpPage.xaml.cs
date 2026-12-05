using AutoMouser.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace AutoMouser.Views;

public sealed partial class HelpPage : Page
{
    public MainViewModel ViewModel => App.ViewModel;

    public HelpPage()
    {
        InitializeComponent();
    }
}
