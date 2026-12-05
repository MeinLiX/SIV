using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using SIV.UI.ViewModels;
using Windows.System;

namespace SIV.App.Pages;

public sealed partial class LoginPage : Page
{
    public LoginViewModel ViewModel { get; private set; } = null!;

    public LoginPage()
    {
        this.InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is LoginViewModel vm)
        {
            ViewModel = vm;
            Bindings.Update();
        }
    }

    private void LoginInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter
            && ViewModel is { IsQrMode: false }
            && ViewModel.LoginCommand.CanExecute(null))
        {
            e.Handled = true;
            ViewModel.LoginCommand.Execute(null);
        }
    }

    private void ErrorBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        ViewModel?.ClearError();
    }
}
