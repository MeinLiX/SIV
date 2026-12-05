using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SIV.UI.ViewModels;

namespace SIV.App.Controls;

public sealed partial class PricingStatusBanner : UserControl
{
    public static readonly DependencyProperty ViewModelProperty = DependencyProperty.Register(
        nameof(ViewModel),
        typeof(PricedInventoryViewModelBase),
        typeof(PricingStatusBanner),
        new PropertyMetadata(null, OnViewModelChanged));

    public PricedInventoryViewModelBase? ViewModel
    {
        get => (PricedInventoryViewModelBase?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public PricingStatusBanner()
    {
        InitializeComponent();
    }

    private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PricingStatusBanner banner)
            banner.Bindings.Update();
    }

    private void ErrorBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        ViewModel?.ClearError();
    }
}
