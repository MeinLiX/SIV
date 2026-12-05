using CommunityToolkit.Mvvm.ComponentModel;

namespace SIV.UI.ViewModels;

public abstract partial class ViewModelBase : ObservableObject
{
    [ObservableProperty]
    private bool _isBusy;

    partial void OnIsBusyChanged(bool value) => OnIsBusyChangedCore(value);

    protected virtual void OnIsBusyChangedCore(bool value)
    {
    }

    [ObservableProperty]
    private string? _errorMessage;

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasError));

    public void ClearError() => ErrorMessage = null;

    [ObservableProperty]
    private string? _statusText;

    partial void OnStatusTextChanged(string? value) => OnStatusTextChangedCore(value);

    protected virtual void OnStatusTextChangedCore(string? value)
    {
    }

    public virtual string Title => GetType().Name.Replace("ViewModel", "");
}
