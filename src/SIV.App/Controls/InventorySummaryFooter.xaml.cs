using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SIV.UI.ViewModels;

namespace SIV.App.Controls;

public sealed partial class InventorySummaryFooter : UserControl
{
    public static readonly DependencyProperty ViewModelProperty = DependencyProperty.Register(
        nameof(ViewModel),
        typeof(PricedInventoryViewModelBase),
        typeof(InventorySummaryFooter),
        new PropertyMetadata(null, OnViewModelChanged));

    public PricedInventoryViewModelBase? ViewModel
    {
        get => (PricedInventoryViewModelBase?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public InventorySummaryFooter()
    {
        InitializeComponent();
    }

    private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is InventorySummaryFooter footer)
            footer.Bindings.Update();
    }
}
