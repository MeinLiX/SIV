using CommunityToolkit.Mvvm.ComponentModel;

namespace SIV.UI.ViewModels;

public abstract partial class ViewModelBase : ObservableObject
{
    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string? _errorMessage;

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasError));

    public void ClearError() => ErrorMessage = null;

    [ObservableProperty]
    private string? _statusText;

    public virtual string Title => GetType().Name.Replace("ViewModel", "");
}
