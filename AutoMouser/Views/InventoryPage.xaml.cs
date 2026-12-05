using AutoMouser.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace AutoMouser.Views;

public sealed partial class InventoryPage : Page
{
    public MainViewModel ViewModel => App.ViewModel;

    public InventoryPage()
    {
        InitializeComponent();
    }
}
