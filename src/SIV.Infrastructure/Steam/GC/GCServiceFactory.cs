using Microsoft.Extensions.Logging;
using SIV.Application.Interfaces;
using SIV.Domain.Games;
using SIV.Infrastructure.Caching;
using SIV.Infrastructure.Http;
using SteamKit2;

namespace SIV.Infrastructure.Steam.GC;

public sealed class GCServiceFactory : IGCServiceFactory, IDisposable
{
    private readonly SteamConnectionService _connection;
    private readonly SteamWebSession _webSession;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IEnumerable<IItemDefinitionProvider> _itemDefs;
    private readonly ISteamMarketRateLimiter? _rateLimiter;
    private readonly CS2SchemaAssetCache? _schemaAssetCache;
    private readonly List<IGameDefinition> _games;
    private readonly Dictionary<uint, IGCService> _cache = new();
    private readonly object _cacheLock = new();
    private int _disposed;

    public IReadOnlyList<IGameDefinition> SupportedGames => _games;

    public GCServiceFactory(
        SteamConnectionService connection,
        SteamWebSession webSession,
        IEnumerable<IGameDefinition> games,
        ILoggerFactory loggerFactory,
        IEnumerable<IItemDefinitionProvider> itemDefs,
        ISteamMarketRateLimiter? rateLimiter = null,
        IAppPaths? paths = null,
        SivHttpClientFactory? httpFactory = null,
        ConditionalHttpFileCache? fileCache = null)
    {
        _connection = connection;
        _webSession = webSession;
        _loggerFactory = loggerFactory;
        _itemDefs = itemDefs;
        _rateLimiter = rateLimiter;
        _games = games.ToList();

        if (paths is not null && httpFactory is not null && fileCache is not null)
        {
            _schemaAssetCache = new CS2SchemaAssetCache(
                paths,
                httpFactory,
                fileCache,
                loggerFactory.CreateLogger<CS2SchemaAssetCache>());
        }

        _connection.Disconnected += OnDisconnected;
    }

    private void OnDisconnected(EResult _) => ResetAll();

    private void ResetAll()
    {
        List<IGCService> toCleanup;
        lock (_cacheLock)
        {
            if (_cache.Count == 0)
                return;

            toCleanup = _cache.Values.ToList();
            _cache.Clear();
        }

        foreach (var gc in toCleanup)
        {
            try
            {
                if (gc is IDisposable disposable)
                    disposable.Dispose();
                else
                    _ = gc.DisconnectAsync();
            }
            catch
            {
            }
        }
    }

    public IGCService Create(IGameDefinition game)
    {
        lock (_cacheLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_cache.TryGetValue(game.AppId, out var existing))
                return existing;

            var itemDef = _itemDefs.FirstOrDefault(d => d.AppId == game.AppId);

            IGCService service = game.AppId switch
            {
                CS2GameDefinition.CS2AppId => new CS2GCService(
                    _connection,
                    _webSession,
                    _loggerFactory.CreateLogger<CS2GCService>(),
                    itemDef,
                    _rateLimiter,
                    _schemaAssetCache),
                _ => throw new NotSupportedException($"Game {game.AppId} is not supported")
            };

            _cache[game.AppId] = service;
            return service;
        }
    }

    public IItemDefinitionProvider? GetItemDefinitionProvider(uint appId)
        => _itemDefs.FirstOrDefault(d => d.AppId == appId);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _connection.Disconnected -= OnDisconnected;
        ResetAll();
        _schemaAssetCache?.Dispose();
    }
}
