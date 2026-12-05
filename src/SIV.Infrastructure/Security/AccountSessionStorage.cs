using SIV.Application.DTOs;
using SIV.Application.Interfaces;
using SIV.Infrastructure.Storage;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SIV.Infrastructure.Security;

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(List<SavedAccount>))]
internal sealed partial class AccountStorageJsonContext : JsonSerializerContext;

public sealed class AccountSessionStorage : IAccountSessionStorage, IDisposable
{
    private const int MaxAccounts = 5;

    private static readonly byte[] MagicHeader = "SIV2"u8.ToArray();
    private static readonly byte[] DpapiEntropy = "SIV.AccountTokens.v2"u8.ToArray();

    private readonly string _manifestPath;
    private readonly string _tokensPath;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public AccountSessionStorage()
        : this(new AppDataPaths())
    {
    }

    public AccountSessionStorage(IAppPaths paths)
        : this(
            (paths ?? throw new ArgumentNullException(nameof(paths))).AccountsManifestPath,
            paths.TokensDir,
            paths.RootDir)
    {
    }

    internal AccountSessionStorage(string basePath)
        : this(Path.Combine(basePath, "accounts.json"), Path.Combine(basePath, "tokens"), basePath)
    {
    }

    private AccountSessionStorage(string manifestPath, string tokensPath, string basePath)
    {
        _manifestPath = manifestPath;
        _tokensPath = tokensPath;
        EnsureSecureTokensDirectory(_tokensPath);
        AtomicFileWriter.CleanupStaleTempFiles(_tokensPath);
        CleanupLegacyKeysDirectory(basePath);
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

            List<string>? evictedAccountNames = null;
            while (accounts.Count > MaxAccounts)
            {
                var oldest = accounts.OrderBy(a => a.LastLogin).First();
                accounts.Remove(oldest);
                evictedAccountNames ??= [];
                evictedAccountNames.Add(oldest.AccountName);
            }

            // Persist the encrypted token before updating the manifest so a DPAPI/disk failure
            // cannot leave an account listed in accounts.json without its backing token file.
            await SaveTokenAsync(account.AccountName, refreshToken).ConfigureAwait(false);
            await SaveManifestAsync(accounts).ConfigureAwait(false);

            if (evictedAccountNames is not null)
            {
                foreach (var evictedName in evictedAccountNames)
                    DeleteTokenFile(evictedName);
            }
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

            var payload = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            return UnprotectToken(payload);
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

            return JsonSerializer.Deserialize(json, AccountStorageJsonContext.Default.ListSavedAccount) ?? [];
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
        var json = JsonSerializer.Serialize(accounts, AccountStorageJsonContext.Default.ListSavedAccount);
        await AtomicFileWriter.WriteAllTextAsync(_manifestPath, json).ConfigureAwait(false);
    }

    private async Task SaveTokenAsync(string accountName, string refreshToken)
    {
        EnsureSecureTokensDirectory(_tokensPath);
        var encrypted = ProtectToken(refreshToken);
        await AtomicFileWriter.WriteAllBytesAsync(GetTokenPath(accountName), encrypted).ConfigureAwait(false);
    }

    internal static byte[] ProtectToken(string refreshToken)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows DPAPI token protection is only supported on Windows.");

        var plainBytes = Encoding.UTF8.GetBytes(refreshToken);
        try
        {
            var encrypted = ProtectedData.Protect(plainBytes, DpapiEntropy, DataProtectionScope.CurrentUser);
            var payload = new byte[MagicHeader.Length + encrypted.Length];
            Buffer.BlockCopy(MagicHeader, 0, payload, 0, MagicHeader.Length);
            Buffer.BlockCopy(encrypted, 0, payload, MagicHeader.Length, encrypted.Length);
            return payload;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    internal static string? UnprotectToken(byte[] payload)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        // Legacy ASP.NET Core DataProtection blobs lack the "SIV2" magic prefix; return null so user re-authenticates once.
        if (payload.Length <= MagicHeader.Length || !payload.AsSpan(0, MagicHeader.Length).SequenceEqual(MagicHeader))
            return null;

        var cipherBytes = payload[MagicHeader.Length..];
        var plainBytes = ProtectedData.Unprotect(cipherBytes, DpapiEntropy, DataProtectionScope.CurrentUser);
        try
        {
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    private static void EnsureSecureTokensDirectory(string tokensPath)
    {
        Directory.CreateDirectory(tokensPath);

        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var currentUser = identity.User;
            if (currentUser is null)
                return;

            var dirInfo = new DirectoryInfo(tokensPath);
            var security = dirInfo.GetAccessControl();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (FileSystemAccessRule existingRule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
                security.RemoveAccessRuleSpecific(existingRule);

            security.AddAccessRule(new FileSystemAccessRule(
                currentUser,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            dirInfo.SetAccessControl(security);
        }
        catch
        {
            // Best-effort ACL restriction; DPAPI CurrentUser scope still binds decryption to the Windows user profile.
        }
    }

    private static void CleanupLegacyKeysDirectory(string basePath)
    {
        try
        {
            var legacyKeysDir = Path.Combine(basePath, "keys");
            if (Directory.Exists(legacyKeysDir))
                Directory.Delete(legacyKeysDir, recursive: true);
        }
        catch
        {
        }
    }

    private void DeleteTokenFile(string accountName)
    {
        AtomicFileWriter.TryDeleteFile(GetTokenPath(accountName));
    }

    private string GetTokenPath(string accountName) =>
        Path.Combine(_tokensPath, Convert.ToHexString(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(accountName.ToLowerInvariant())))[..16]);

    public void Dispose()
    {
        _lock.Dispose();
    }
}
