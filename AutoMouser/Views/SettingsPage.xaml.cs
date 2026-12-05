using AutoMouser.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace AutoMouser.Views;

public sealed partial class SettingsPage : Page
{
    public MainViewModel ViewModel => App.ViewModel;

    public SettingsPage()
    {
        InitializeComponent();
    }
}
