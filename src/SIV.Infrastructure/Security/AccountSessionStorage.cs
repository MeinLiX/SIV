using Microsoft.AspNetCore.DataProtection;
using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using System.Text;
using System.Text.Json;

namespace SIV.Infrastructure.Security;

public sealed class AccountSessionStorage : IAccountSessionStorage, IDisposable
{
    private const int MaxAccounts = 5;

    private readonly string _manifestPath;
    private readonly string _tokensPath;
    private readonly IDataProtector _protector;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public AccountSessionStorage(IDataProtectionProvider dpProvider)
        : this(dpProvider, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SIV"))
    {
    }

    internal AccountSessionStorage(IDataProtectionProvider dpProvider, string basePath)
    {
        _manifestPath = Path.Combine(basePath, "accounts.json");
        _tokensPath = Path.Combine(basePath, "tokens");
        Directory.CreateDirectory(_tokensPath);
        _protector = dpProvider.CreateProtector("SIV.AccountTokens");
    }

    public async Task<IReadOnlyList<SavedAccount>> GetSavedAccountsAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            var accounts = await LoadManifestAsync().ConfigureAwait(false);
            return accounts.OrderByDescending(a => a.LastLogin).ToList();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task SaveAccountAsync(SavedAccount account, string refreshToken)
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            var accounts = await LoadManifestAsync().ConfigureAwait(false);

            accounts.RemoveAll(a => a.AccountName.Equals(account.AccountName, StringComparison.OrdinalIgnoreCase));

            accounts.Add(account);

            if (accounts.Count > MaxAccounts)
            {
                var oldest = accounts.OrderBy(a => a.LastLogin).First();
                accounts.Remove(oldest);
                DeleteTokenFile(oldest.AccountName);
            }

            await SaveManifestAsync(accounts).ConfigureAwait(false);
            await SaveTokenAsync(account.AccountName, refreshToken).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<string?> GetRefreshTokenAsync(string accountName)
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            var path = GetTokenPath(accountName);
            if (!File.Exists(path)) return null;

            var encrypted = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            var decrypted = _protector.Unprotect(encrypted);
            return Encoding.UTF8.GetString(decrypted);
        }
        catch
        {
            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task RemoveAccountAsync(string accountName)
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            var accounts = await LoadManifestAsync().ConfigureAwait(false);
            accounts.RemoveAll(a => a.AccountName.Equals(accountName, StringComparison.OrdinalIgnoreCase));
            await SaveManifestAsync(accounts).ConfigureAwait(false);
            DeleteTokenFile(accountName);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<List<SavedAccount>> LoadManifestAsync()
    {
        if (!File.Exists(_manifestPath))
            return [];

        try
        {
            var json = await File.ReadAllTextAsync(_manifestPath).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
                return [];

            return JsonSerializer.Deserialize<List<SavedAccount>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
        catch (IOException)
        {
            return [];
        }
    }

    private async Task SaveManifestAsync(List<SavedAccount> accounts)
    {
        var dir = Path.GetDirectoryName(_manifestPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(accounts, JsonOptions);
        await WriteAllTextAtomicAsync(_manifestPath, json).ConfigureAwait(false);
    }

    private async Task SaveTokenAsync(string accountName, string refreshToken)
    {
        Directory.CreateDirectory(_tokensPath);
        var encrypted = _protector.Protect(Encoding.UTF8.GetBytes(refreshToken));
        await WriteAllBytesAtomicAsync(GetTokenPath(accountName), encrypted).ConfigureAwait(false);
    }

    private static async Task WriteAllTextAtomicAsync(string path, string content)
    {
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tempPath, content).ConfigureAwait(false);
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    private static async Task WriteAllBytesAtomicAsync(string path, byte[] bytes)
    {
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(tempPath, bytes).ConfigureAwait(false);
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    private void DeleteTokenFile(string accountName)
    {
        TryDeleteFile(GetTokenPath(accountName));
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    private string GetTokenPath(string accountName) =>
        Path.Combine(_tokensPath, Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes(accountName.ToLowerInvariant())))[..16]);

    public void Dispose()
    {
        _lock.Dispose();
    }
}
