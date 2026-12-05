using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QRCoder;
using SIV.Application.Interfaces;
using SIV.Domain.Enums;
using SIV.UI.Services;

namespace SIV.UI.ViewModels;

public partial class LoginViewModel : ViewModelBase, IDisposable
{
    private readonly IAuthService _auth;
    private readonly Action _onLoginSuccess;
    private readonly Action? _onCancel;
    private readonly UiThreadDispatcher _dispatcher = new();
    private CancellationTokenSource? _qrCts;
    private bool _disposed;

    [ObservableProperty]
    private string _username = string.Empty;

    [ObservableProperty]
    private string _password = string.Empty;

    [ObservableProperty]
    private string _twoFactorCode = string.Empty;

    [ObservableProperty]
    private bool _isTwoFactorRequired;

    [ObservableProperty]
    private bool _isQrMode;

    [ObservableProperty]
    private byte[]? _qrCodePngBytes;

    [ObservableProperty]
    private bool _isReAuth;

    [ObservableProperty]
    private bool _canCancel;

    public override string Title => "Login";

    public LoginViewModel(IAuthService auth, Action onLoginSuccess, Action? onCancel = null, string? prefillUsername = null)
    {
        _auth = auth;
        _onLoginSuccess = onLoginSuccess;
        _onCancel = onCancel;

        if (prefillUsername is not null)
        {
            Username = prefillUsername;
            IsReAuth = true;
        }

        CanCancel = onCancel is not null;
    }

    protected override void OnIsBusyChangedCore(bool value)
    {
        LoginCommand.NotifyCanExecuteChanged();
        LoginViaQrCommand.NotifyCanExecuteChanged();
    }

    private bool CanStartLogin() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanStartLogin))]
    private async Task LoginAsync(CancellationToken ct)
    {
        if (IsBusy || _disposed)
            return;

        ErrorMessage = null;

        if (string.IsNullOrWhiteSpace(Username))
        {
            ErrorMessage = "Username is required";
            return;
        }
        if (string.IsNullOrWhiteSpace(Password))
        {
            ErrorMessage = "Password is required";
            return;
        }

        IsBusy = true;
        StatusText = "Connecting to Steam...";

        try
        {
            var code = string.IsNullOrWhiteSpace(TwoFactorCode) ? null : TwoFactorCode;
            var result = await _auth.LoginAsync(Username, Password, code, ct);
            if (_disposed)
                return;

            switch (result.Type)
            {
                case AuthResultType.Success:
                    ClearSensitiveInputs();
                    StatusText = "Logged in successfully";
                    _onLoginSuccess();
                    break;
                case AuthResultType.SteamGuardRequired:
                case AuthResultType.MobileAuthRequired:
                    TwoFactorCode = string.Empty;
                    IsTwoFactorRequired = true;
                    StatusText = result.Message;
                    break;
                default:
                    TwoFactorCode = string.Empty;
                    ErrorMessage = result.Message ?? "Login failed";
                    StatusText = null;
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            TwoFactorCode = string.Empty;
            StatusText = "Operation cancelled";
        }
        catch (Exception ex)
        {
            TwoFactorCode = string.Empty;
            ErrorMessage = ex.Message;
            StatusText = null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartLogin))]
    private async Task LoginViaQrAsync(CancellationToken ct)
    {
        if (IsBusy || _disposed)
            return;

        ClearSensitiveInputs();
        ErrorMessage = null;
        var qrCts = CtsHelper.Replace(ref _qrCts, ct);
        var linkedCt = qrCts.Token;

        IsQrMode = true;
        IsBusy = true;
        StatusText = "Scan QR code with Steam Mobile App...";

        try
        {
            var result = await _auth.LoginViaQrAsync(url =>
            {
                if (_disposed || linkedCt.IsCancellationRequested)
                    return;

                var pngBytes = GenerateQrPng(url);
                _dispatcher.Post(() =>
                {
                    if (!_disposed && !linkedCt.IsCancellationRequested && IsQrMode)
                        QrCodePngBytes = pngBytes;
                });
            }, linkedCt);

            if (_disposed || linkedCt.IsCancellationRequested)
                return;

            if (result.Type == AuthResultType.Success)
            {
                StatusText = "Logged in successfully";
                _onLoginSuccess();
            }
            else
            {
                ErrorMessage = result.Message ?? "QR login failed";
                StatusText = null;
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = null;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            StatusText = null;
        }
        finally
        {
            IsBusy = false;
            CtsHelper.TryDisposeIfCurrent(ref _qrCts, qrCts);
        }
    }

    [RelayCommand]
    private void CancelQr()
    {
        CtsHelper.CancelAndDispose(ref _qrCts);
        IsQrMode = false;
        QrCodePngBytes = null;
        StatusText = null;
    }

    [RelayCommand]
    private void CancelLogin()
    {
        ClearSensitiveInputs();
        CtsHelper.CancelAndDispose(ref _qrCts);
        _onCancel?.Invoke();
    }

    private void ClearSensitiveInputs()
    {
        Password = string.Empty;
        TwoFactorCode = string.Empty;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        ClearSensitiveInputs();
        CtsHelper.CancelAndDispose(ref _qrCts);
        GC.SuppressFinalize(this);
    }

    private static byte[] GenerateQrPng(string url)
    {
        using var qrGenerator = new QRCodeGenerator();
        using var qrCodeData = qrGenerator.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        var qrCode = new PngByteQRCode(qrCodeData);
        return qrCode.GetGraphic(8);
    }
}
