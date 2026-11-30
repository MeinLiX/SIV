using SIV.Application.Interfaces;
using SIV.Domain.Entities;

namespace SIV.Infrastructure.Steam;

public sealed class InventoryService : IInventoryService, IDisposable
{
    private readonly IGCServiceFactory _gcFactory;
    private readonly SemaphoreSlim _connectLock = new(1, 1);

    public InventoryService(IGCServiceFactory gcFactory)
    {
        _gcFactory = gcFactory;
    }

    public async Task<IReadOnlyList<InventoryItem>> GetInventoryAsync(uint appId, CancellationToken ct = default)
    {
        var gc = await GetOrConnectAsync(appId, ct).ConfigureAwait(false);
        return await gc.RequestInventoryAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<InventoryItem>> GetCasketContentsAsync(uint appId, ulong casketId, CancellationToken ct = default)
    {
        var gc = await GetOrConnectAsync(appId, ct).ConfigureAwait(false);
        return await gc.RequestCasketContentsAsync(casketId, ct: ct).ConfigureAwait(false);
    }

    private async Task<IGCService> GetOrConnectAsync(uint appId, CancellationToken ct)
    {
        var game = _gcFactory.SupportedGames.First(g => g.AppId == appId);
        var gc = _gcFactory.Create(game);

        if (gc.IsConnected)
            return gc;

        await _connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            gc = _gcFactory.Create(game);
            if (!gc.IsConnected)
                await gc.ConnectAsync(ct).ConfigureAwait(false);

            return gc;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public void Dispose()
    {
        _connectLock.Dispose();
    }
}
