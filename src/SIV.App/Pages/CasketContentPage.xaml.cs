using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using SIV.UI.ViewModels;

namespace SIV.App.Pages;

public sealed partial class CasketContentPage : Page
{
    public CasketDetailViewModel ViewModel { get; private set; } = null!;

    public CasketContentPage()
    {
        this.InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is CasketDetailViewModel vm)
        {
            ViewModel = vm;
            Bindings.Update();
        }
    }

    private void ErrorBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        ViewModel?.ClearError();
    }
}
