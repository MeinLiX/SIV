using Microsoft.Extensions.Logging;
using ProtoBuf;
using SIV.Application.Interfaces;
using SIV.Application.Validation;
using SIV.Domain.Entities;
using SIV.Domain.Enums;
using SIV.Infrastructure.Protos;
using SteamKit2;
using SteamKit2.GC;
using SteamKit2.Internal;

namespace SIV.Infrastructure.Steam.GC;

public sealed class CS2GCService : IGCService, IDisposable
{
    private const uint CS2GcHelloVersion = 2000202;
    private const uint EMsgGCClientHello = 4006;
    private const uint EMsgGCClientWelcome = 4004;
    private const uint EMsgGCClientConnectionStatus = 4009;
    private const uint EMsgMatchmakingClientHello = 9109;
    private const uint EMsgMatchmakingClientHelloResponse = 9110;
    private const uint EMsgClientLogonFatalError = 9187;
    private const int CSOTypeEconItem = 1;
    private const uint EMsgGCCasketItemLoadContents = 1094;
    private const uint EMsgGCItemCustomizationNotification = 1090;
    private const uint EMsgSOSingleObject = 21;
    private const uint CasketContentsNotification = 1012;
    private const int MaxHelloRetries = 5;
    private static readonly TimeSpan HelloRetryInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan GcRequestTimeout = TimeSpan.FromSeconds(90);

    private readonly SteamConnectionService _connection;
    private readonly ILogger<CS2GCService> _logger;
    private readonly IItemDefinitionProvider? _itemDefs;
    private readonly CS2SchemaAssetCache _schemaAssetCache;
    private readonly CS2InventoryItemMapper _mapper;
    private readonly CS2WebInventoryEnricher _webEnricher;
    private readonly CS2MarketIconFetcher _marketIconFetcher;
    private readonly SemaphoreSlim _casketLock = new(1, 1);
    private readonly object _stateLock = new();

    private TaskCompletionSource<List<CSOEconItem>>? _inventoryTcs;
    private TaskCompletionSource<List<CSOEconItem>>? _casketTcs;
    private readonly List<CSOEconItem> _pendingCasketItems = [];
    private readonly HashSet<ulong> _loadedCasketIds = [];
    private List<CSOEconItem>? _cachedItems;
    private List<CSOEconItem>? _allRawItems;
    private IDisposable? _gcSubscription;
    private CancellationTokenSource? _helloRetryCts;
    private volatile bool _isConnected;
    private int _disposed;

    public uint AppId => CS2GameDefinition.CS2AppId;
    public bool IsConnected => _isConnected;

    public CS2GCService(
        SteamConnectionService connection,
        SteamWebSession webSession,
        ILogger<CS2GCService> logger,
        IItemDefinitionProvider? itemDefs = null,
        ISteamMarketRateLimiter? rateLimiter = null,
        CS2SchemaAssetCache? schemaAssetCache = null)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _itemDefs = itemDefs;
        _schemaAssetCache = schemaAssetCache ?? CS2SchemaAssetCache.Shared;
        _mapper = new CS2InventoryItemMapper(itemDefs, logger);
        _webEnricher = new CS2WebInventoryEnricher(webSession, itemDefs, _mapper, rateLimiter, logger);
        _marketIconFetcher = new CS2MarketIconFetcher(webSession, itemDefs, rateLimiter, logger);
    }

    public Task ConnectAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (_isConnected)
        {
            _logger.LogInformation("CS2 Game Coordinator is already connected");
            return Task.CompletedTask;
        }

        _logger.LogInformation("Connecting to CS2 Game Coordinator");
        lock (_stateLock)
        {
            _cachedItems = null;
            _allRawItems = null;
            _loadedCasketIds.Clear();
        }
        _webEnricher.Clear();

        _gcSubscription?.Dispose();
        _gcSubscription = _connection.CallbackManager.Subscribe<SteamGameCoordinator.MessageCallback>(OnGCMessage);

        if (_connection.IsPlayingBlocked)
        {
            _gcSubscription.Dispose();
            _gcSubscription = null;

            var message = _connection.BlockingAppId is uint appId
                ? $"Steam reports that game playing is currently blocked by another client session (AppId={appId})."
                : "Steam reports that game playing is currently blocked by another client session.";

            _logger.LogWarning("{Message}", message);
            throw new InvalidOperationException(message);
        }

        var playGame = new ClientMsgProtobuf<CMsgClientGamesPlayed>(EMsg.ClientGamesPlayed);
        playGame.Body.games_played.Add(new CMsgClientGamesPlayed.GamePlayed { game_id = CS2GameDefinition.CS2AppId });
        _connection.Client.Send(playGame);

        _isConnected = true;
        return Task.CompletedTask;
    }

    public Task DisconnectAsync()
    {
        if (_connection.IsConnected)
        {
            var stopGame = new ClientMsgProtobuf<CMsgClientGamesPlayed>(EMsg.ClientGamesPlayed);
            _connection.Client.Send(stopGame);
        }

        _gcSubscription?.Dispose();
        _gcSubscription = null;

        TaskCompletionSource<List<CSOEconItem>>? invTcs;
        TaskCompletionSource<List<CSOEconItem>>? casketTcs;
        CancellationTokenSource? retryCts;

        lock (_stateLock)
        {
            invTcs = _inventoryTcs;
            casketTcs = _casketTcs;
            retryCts = _helloRetryCts;
            _inventoryTcs = null;
            _casketTcs = null;
            _helloRetryCts = null;
            _pendingCasketItems.Clear();
            _loadedCasketIds.Clear();
            _allRawItems = null;
            _cachedItems = null;
            _isConnected = false;
        }

        _webEnricher.Clear();

        try { retryCts?.Cancel(); } catch { }
        retryCts?.Dispose();

        var disconnectEx = new OperationCanceledException("Disconnected from CS2 Game Coordinator.");
        invTcs?.TrySetException(disconnectEx);
        casketTcs?.TrySetException(disconnectEx);

        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<InventoryItem>> RequestInventoryAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _logger.LogInformation("Requesting CS2 inventory via GC");

        List<CSOEconItem>? cached;
        lock (_stateLock)
        {
            cached = _cachedItems;
            _cachedItems = null;
        }

        if (cached is not null)
            return await MapAndEnrichInventoryAsync(cached, "cached items", ct).ConfigureAwait(false);

        // Single-flight coalescing: overlapping callers share one GC welcome handshake instead of clobbering _inventoryTcs.
        TaskCompletionSource<List<CSOEconItem>> tcs;
        CancellationTokenSource? startedRetryCts = null;

        lock (_stateLock)
        {
            if (_inventoryTcs is { Task.IsCompleted: false } existing)
            {
                tcs = existing;
            }
            else
            {
                tcs = new TaskCompletionSource<List<CSOEconItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
                startedRetryCts = new CancellationTokenSource();
                _inventoryTcs = tcs;
                _helloRetryCts?.Cancel();
                _helloRetryCts?.Dispose();
                _helloRetryCts = startedRetryCts;
            }
        }

        if (startedRetryCts is not null)
            _ = SendGCHelloWithRetriesAsync(tcs, startedRetryCts.Token);

        try
        {
            var items = await tcs.Task.WaitAsync(GcRequestTimeout, ct).ConfigureAwait(false);
            return await MapAndEnrichInventoryAsync(items, "GC", ct).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            ClearInventoryWaiterIfCurrent(tcs);
            _logger.LogError(ex, "Timed out waiting for CS2 inventory welcome after {TimeoutSeconds}s", GcRequestTimeout.TotalSeconds);
            throw new TimeoutException("Timed out waiting for the CS2 Game Coordinator inventory response.", ex);
        }
        finally
        {
            if (tcs.Task.IsCompleted)
                ClearInventoryWaiterIfCurrent(tcs);
        }
    }

    public async Task<IReadOnlyList<InventoryItem>> RequestCasketContentsAsync(ulong casketId, bool forceRefresh = false, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (!forceRefresh && TryGetCachedCasketItems(casketId, out var cachedCasketItems))
        {
            _logger.LogInformation(
                "Found {Count} items for CasketId={CasketId} already in SO cache, skipping GC request",
                cachedCasketItems.Count, casketId);
            await EnsureIconsLoadedAsync(ct).ConfigureAwait(false);
            return MapAndEnrichCasketItems(cachedCasketItems, casketId);
        }

        var lockAcquired = false;
        try
        {
            await _casketLock.WaitAsync(ct).ConfigureAwait(false);
            lockAcquired = true;

            if (!forceRefresh && TryGetCachedCasketItems(casketId, out var cachedAfterWait))
            {
                await EnsureIconsLoadedAsync(ct).ConfigureAwait(false);
                return MapAndEnrichCasketItems(cachedAfterWait, casketId);
            }

            var casketTcs = new TaskCompletionSource<List<CSOEconItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_stateLock)
            {
                _casketTcs = casketTcs;
                _pendingCasketItems.Clear();
            }

            _logger.LogInformation("Requesting CS2 casket contents for CasketId={CasketId} via GC", casketId);
            var msg = new ClientGCMsgProtobuf<CMsgCasketItem>(EMsgGCCasketItemLoadContents);
            msg.Body.CasketItemId = casketId;
            _connection.GameCoordinator.Send(msg, CS2GameDefinition.CS2AppId);

            try
            {
                var items = await casketTcs.Task.WaitAsync(GcRequestTimeout, ct).ConfigureAwait(false);
                lock (_stateLock)
                {
                    _loadedCasketIds.Add(casketId);
                    _allRawItems ??= [];
                    _allRawItems.RemoveAll(i => CS2InventoryItemMapper.IsContainedInCasket(i)
                        && CS2InventoryItemMapper.GetCasketIdFromAttributes(i) == casketId);
                    _allRawItems.AddRange(items);
                }

                await EnsureIconsLoadedAsync(ct).ConfigureAwait(false);
                return MapAndEnrichCasketItems(items, casketId);
            }
            catch (TimeoutException ex)
            {
                _logger.LogError(ex, "Timed out waiting for casket contents after {TimeoutSeconds}s", GcRequestTimeout.TotalSeconds);
                throw new TimeoutException("Timed out waiting for casket contents from the Game Coordinator.", ex);
            }
            finally
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_casketTcs, casketTcs))
                        _casketTcs = null;
                    _pendingCasketItems.Clear();
                }
            }
        }
        finally
        {
            if (lockAcquired)
            {
                try
                {
                    _casketLock.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    public Task<int?> GetInventoryCountAsync(CancellationToken ct = default)
    {
        var steamId64 = _connection.SteamId?.ConvertToUInt64();
        return steamId64 is null
            ? Task.FromResult<int?>(null)
            : _webEnricher.GetInventoryCountAsync(steamId64.Value, ct);
    }

    public Task FetchIconsFromMarketAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default)
        => _marketIconFetcher.FetchIconsFromMarketAsync(marketHashNames, ct);

    // Preserved internal/private shims for CS2ItemsGameSchemaTests & CS2ItemDefinitionProviderTests reflection coverage.
    internal InventoryItem MapToInventoryItem(CSOEconItem proto)
        => _mapper.MapToInventoryItem(proto);

    private static void ShareIconsByDefIndex(List<InventoryItem> items)
        => CS2WebInventoryEnricher.ShareIconsByDefIndex(items);

    private static ItemExterior GetExterior(float wear)
        => CS2InventoryItemMapper.GetExterior(wear);

    internal static string BuildGroupKey(
        uint defIndex,
        int paintIndex,
        float paintWear,
        bool isCasket,
        int stickerKitId = 0,
        int keychainId = 0,
        int quality = 0,
        int graffitiTintId = 0)
        => CS2InventoryItemMapper.BuildGroupKey(defIndex, paintIndex, paintWear, isCasket, stickerKitId, keychainId, quality, graffitiTintId);

    internal static bool IsAllowedSteamCdnUrl(string url)
        => SteamCdnUrl.IsAllowed(url);

    private bool TryGetCachedCasketItems(ulong casketId, out List<CSOEconItem> items)
    {
        lock (_stateLock)
        {
            var hasExplicitLoad = _loadedCasketIds.Contains(casketId);
            if (_allRawItems is { Count: > 0 })
            {
                var found = _allRawItems
                    .Where(i => CS2InventoryItemMapper.IsContainedInCasket(i)
                        && CS2InventoryItemMapper.GetCasketIdFromAttributes(i) == casketId)
                    .ToList();

                if (found.Count > 0 || hasExplicitLoad)
                {
                    items = found;
                    return true;
                }
            }
            else if (hasExplicitLoad)
            {
                items = [];
                return true;
            }
        }

        items = [];
        return false;
    }

    private async Task<List<InventoryItem>> MapAndEnrichInventoryAsync(List<CSOEconItem> rawItems, string sourceLabel, CancellationToken ct)
    {
        await EnsureIconsLoadedAsync(ct).ConfigureAwait(false);
        var inventoryItems = rawItems
            .Where(static i => !CS2InventoryItemMapper.IsContainedInCasket(i))
            .Select(_mapper.MapToInventoryItem)
            .ToList();
        CS2InventoryItemMapper.ApplyAcquiredOrder(inventoryItems);
        _logger.LogInformation(
            "Received {Total} items from {Source}, {Filtered} in inventory ({Excluded} casket-contained excluded)",
            rawItems.Count, sourceLabel, inventoryItems.Count, rawItems.Count - inventoryItems.Count);

        var steamId64 = _connection.SteamId?.ConvertToUInt64();
        if (steamId64 is not null)
            await _webEnricher.EnrichFromWebApiAsync(steamId64.Value, inventoryItems, ct).ConfigureAwait(false);

        return inventoryItems;
    }

    private List<InventoryItem> MapAndEnrichCasketItems(List<CSOEconItem> items, ulong casketId)
    {
        var nonTradableIds = new HashSet<ulong>();
        var casketMapped = new List<InventoryItem>(items.Count);
        foreach (var raw in items)
        {
            if (CS2InventoryItemMapper.HasCannotTradeAttribute(raw))
                nonTradableIds.Add(raw.Id);
            var mapped = _mapper.MapToInventoryItem(raw);
            mapped.ContainedInCasketId = casketId;
            casketMapped.Add(mapped);
        }
        CS2InventoryItemMapper.ApplyAcquiredOrder(casketMapped);
        _webEnricher.EnrichItemsFromCachedWebApi(casketMapped, nonTradableIds);
        return casketMapped;
    }

    private Task EnsureIconsLoadedAsync(CancellationToken ct)
        => _itemDefs?.EnsureIconsLoadedAsync(ct) ?? Task.CompletedTask;

    private void ClearInventoryWaiterIfCurrent(TaskCompletionSource<List<CSOEconItem>> tcs)
    {
        CancellationTokenSource? retryCts = null;
        lock (_stateLock)
        {
            if (ReferenceEquals(_inventoryTcs, tcs))
            {
                _inventoryTcs = null;
                retryCts = _helloRetryCts;
                _helloRetryCts = null;
            }
        }

        if (retryCts is not null)
        {
            try { retryCts.Cancel(); } catch { }
            retryCts.Dispose();
        }
    }

    private async Task SendGCHelloWithRetriesAsync(TaskCompletionSource<List<CSOEconItem>> targetTcs, CancellationToken ct)
    {
        try
        {
            for (var attempt = 0; attempt < MaxHelloRetries; attempt++)
            {
                if (ct.IsCancellationRequested || targetTcs.Task.IsCompleted)
                    return;

                if (attempt > 0)
                {
                    _logger.LogInformation("Retrying GC hello (attempt {Attempt}/{Max})", attempt + 1, MaxHelloRetries);
                    await Task.Delay(HelloRetryInterval, ct).ConfigureAwait(false);
                    if (targetTcs.Task.IsCompleted)
                        return;
                }

                SendGCHello();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send CS2 GC hello");
            ClearInventoryWaiterIfCurrent(targetTcs);
            targetTcs.TrySetException(ex);
        }
    }

    private void SendGCHello()
    {
        var gcVersion = _schemaAssetCache.GetCachedClientVersion(CS2GcHelloVersion);
        _logger.LogInformation("Sending CS2 GC hello (Version={Version})", gcVersion);
        var hello = new ClientGCMsgProtobuf<GCMsgClientHello>(EMsgGCClientHello);
        hello.Body.Version = gcVersion;
        _connection.GameCoordinator.Send(hello, CS2GameDefinition.CS2AppId);

        _logger.LogInformation("Sending CS2 matchmaking hello");
        var matchmakingHello = new ClientGCMsgProtobuf<CMsgGCCStrike15_v2_MatchmakingClient2GCHello>(EMsgMatchmakingClientHello);
        _connection.GameCoordinator.Send(matchmakingHello, CS2GameDefinition.CS2AppId);
    }

    private void OnGCMessage(SteamGameCoordinator.MessageCallback cb)
    {
        if (cb.AppID != CS2GameDefinition.CS2AppId) return;

        var rawEmsg = cb.EMsg;
        var emsg = rawEmsg & ~0x80000000u;
        _logger.LogInformation(
            "GC message received: RawEMsg={RawEMsg}, EMsg={EMsg}, IsProto={IsProto}, AppId={AppId}",
            rawEmsg, emsg, cb.IsProto, cb.AppID);

        switch (emsg)
        {
            case EMsgGCClientWelcome:
                HandleClientWelcome(cb.Message);
                break;
            case EMsgGCClientConnectionStatus:
                HandleClientConnectionStatus(cb.Message);
                break;
            case EMsgMatchmakingClientHelloResponse:
                HandleMatchmakingHello(cb.Message);
                break;
            case EMsgClientLogonFatalError:
                HandleClientLogonFatalError(cb.Message);
                break;
            case EMsgGCItemCustomizationNotification:
                HandleItemCustomizationNotification(cb.Message);
                break;
            case EMsgSOSingleObject:
                HandleSOSingleObject(cb.Message);
                break;
            default:
                bool hasCasketRequest;
                bool hasInventoryRequest;
                lock (_stateLock)
                {
                    hasCasketRequest = _casketTcs is not null;
                    hasInventoryRequest = _inventoryTcs is not null;
                }
                if (hasCasketRequest && TryHandleCasketCache(cb.Message, emsg))
                    break;
                if (hasInventoryRequest && TryHandleSubscribedCache(cb.Message, emsg))
                    break;

                _logger.LogInformation("Ignoring unsupported CS2 GC message {EMsg}", emsg);
                break;
        }
    }

    private void HandleClientWelcome(IPacketGCMsg packetMsg)
    {
        var welcome = new ClientGCMsgProtobuf<CMsgLegacySource1ClientWelcome>(packetMsg);
        _logger.LogInformation("GC Welcome received, cache count: {Count}", welcome.Body.Outofdate_Subscribed_Caches.Count);

        if (welcome.Body.GameData is { Length: > 0 })
        {
            using var ms = new MemoryStream(welcome.Body.GameData);
            var gameData = Serializer.Deserialize<CMsgGCCStrike15Welcome>(ms);
            _logger.LogInformation(
                "CS2 welcome game data received: StoreItemHash={StoreItemHash}, GsCookieId={GsCookieId}, UniqueId={UniqueId}",
                gameData.StoreItemHash, gameData.GsCookieId, gameData.UniqueId);
        }

        CompleteInventoryRequest(welcome.Body.Outofdate_Subscribed_Caches, "GC welcome");
    }

    private void HandleClientConnectionStatus(IPacketGCMsg packetMsg)
    {
        try
        {
            var msg = new ClientGCMsgProtobuf<CMsgConnectionStatus>(packetMsg);
            _logger.LogInformation(
                "GC connection status received: Status={Status}, QueuePosition={QueuePos}, WaitSeconds={Wait}",
                msg.Body.Status, msg.Body.QueuePosition, msg.Body.WaitSeconds);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse GC connection status message");
        }
    }

    private void HandleItemCustomizationNotification(IPacketGCMsg packetMsg)
    {
        try
        {
            var msg = new ClientGCMsgProtobuf<CMsgGCItemCustomizationNotification>(packetMsg);
            _logger.LogInformation(
                "GC item customization notification: Request={Request}, ItemIds=[{ItemIds}]",
                msg.Body.Request, string.Join(", ", msg.Body.ItemId));

            if (msg.Body.Request == CasketContentsNotification)
            {
                List<CSOEconItem> snapshot;
                TaskCompletionSource<List<CSOEconItem>>? tcs;
                lock (_stateLock)
                {
                    snapshot = new List<CSOEconItem>(_pendingCasketItems);
                    _pendingCasketItems.Clear();
                    tcs = _casketTcs;
                }
                _logger.LogInformation("Casket contents notification received. Completing with {Count} pending items.", snapshot.Count);
                tcs?.TrySetResult(snapshot);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse item customization notification");
        }
    }

    private void HandleSOSingleObject(IPacketGCMsg packetMsg)
    {
        try
        {
            var msg = new ClientGCMsgProtobuf<CMsgSOSingleObject>(packetMsg);
            if (msg.Body.TypeId == CSOTypeEconItem && msg.Body.ObjectData is { Length: > 0 })
            {
                var item = CS2EconItemProtoReader.ParseEconItem(msg.Body.ObjectData);

                var added = false;
                lock (_stateLock)
                {
                    if (_casketTcs is { Task.IsCompleted: false })
                    {
                        _pendingCasketItems.Add(item);
                        added = true;
                    }
                }

                if (added && _logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("Casket item received via SO update: ItemId={Id}, DefIndex={DefIndex}", item.Id, item.DefIndex);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to parse SO single object message");
        }
    }

    private bool TryHandleCasketCache(IPacketGCMsg packetMsg, uint emsg)
    {
        try
        {
            var cache = new ClientGCMsgProtobuf<CMsgSOCacheSubscribed>(packetMsg);
            if (cache.Body.Objects.Count == 0)
                return false;

            _logger.LogInformation("Treating GC message {EMsg} as casket SO cache with {Count} object groups", emsg, cache.Body.Objects.Count);

            var items = new List<CSOEconItem>();
            foreach (var obj in cache.Body.Objects)
            {
                if (obj.TypeId != CSOTypeEconItem) continue;
                foreach (var data in obj.ObjectData)
                    items.Add(CS2EconItemProtoReader.ParseEconItem(data));
            }

            if (items.Count > 0)
            {
                _logger.LogInformation("Parsed {Count} casket items from GC message {EMsg}", items.Count, emsg);
                TaskCompletionSource<List<CSOEconItem>>? tcs;
                lock (_stateLock)
                    tcs = _casketTcs;
                tcs?.TrySetResult(items);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "GC message {EMsg} could not be parsed as casket SO cache", emsg);
            return false;
        }
    }

    private void HandleMatchmakingHello(IPacketGCMsg packetMsg)
    {
        var hello = new ClientGCMsgProtobuf<CMsgGCCStrike15_v2_MatchmakingGC2ClientHello>(packetMsg);
        _logger.LogInformation("CS2 matchmaking hello received for AccountId={AccountId}", hello.Body.AccountId);
    }

    private void HandleClientLogonFatalError(IPacketGCMsg packetMsg)
    {
        var fatal = new ClientGCMsgProtobuf<CMsgGCCStrike15_v2_ClientLogonFatalError>(packetMsg);
        var message = string.IsNullOrWhiteSpace(fatal.Body.Message)
            ? $"CS2 GC login failed with error code {fatal.Body.ErrorCode}."
            : $"CS2 GC login failed: {fatal.Body.Message} (code {fatal.Body.ErrorCode}).";

        if (!string.IsNullOrWhiteSpace(fatal.Body.Country))
            message += $" Country: {fatal.Body.Country}.";

        _logger.LogError(
            "CS2 GC fatal logon error received. ErrorCode={ErrorCode}, Message={Message}, Country={Country}",
            fatal.Body.ErrorCode, fatal.Body.Message, fatal.Body.Country);

        var ex = new InvalidOperationException(message);
        TaskCompletionSource<List<CSOEconItem>>? invTcs;
        TaskCompletionSource<List<CSOEconItem>>? casketTcs;
        lock (_stateLock)
        {
            invTcs = _inventoryTcs;
            casketTcs = _casketTcs;
        }
        invTcs?.TrySetException(ex);
        casketTcs?.TrySetException(ex);
    }

    private bool TryHandleSubscribedCache(IPacketGCMsg packetMsg, uint emsg)
    {
        try
        {
            var cache = new ClientGCMsgProtobuf<CMsgSOCacheSubscribed>(packetMsg);
            if (cache.Body.Objects.Count == 0)
                return false;

            _logger.LogInformation(
                "Treating GC message {EMsg} as subscribed cache fallback with {Count} object groups",
                emsg, cache.Body.Objects.Count);

            CompleteInventoryRequest([cache.Body], $"GC fallback message {emsg}");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "GC message {EMsg} could not be parsed as subscribed cache", emsg);
            return false;
        }
    }

    private void CompleteInventoryRequest(IEnumerable<CMsgSOCacheSubscribed> caches, string source)
    {
        try
        {
            var allItems = new List<CSOEconItem>();

            foreach (var cache in caches)
            {
                foreach (var obj in cache.Objects)
                {
                    _logger.LogInformation("SO cache group from {Source}: TypeId={TypeId}, ObjectCount={Count}", source, obj.TypeId, obj.ObjectData.Count);
                    if (obj.TypeId != CSOTypeEconItem) continue;

                    foreach (var data in obj.ObjectData)
                        allItems.Add(CS2EconItemProtoReader.ParseEconItem(data));
                }
            }

            _logger.LogInformation("Parsed {Count} items from {Source}", allItems.Count, source);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Distinct econ attribute ids from {Source}: {Ids}",
                    source, string.Join(", ", allItems.SelectMany(i => i.Attribute).Select(a => a.DefIndex).Distinct().OrderBy(i => i)));
            }

            TaskCompletionSource<List<CSOEconItem>>? invTcs;
            CancellationTokenSource? retryCts = null;
            lock (_stateLock)
            {
                _allRawItems = allItems;
                _loadedCasketIds.Clear();
                invTcs = _inventoryTcs;
                if (invTcs is null)
                {
                    _cachedItems = allItems;
                }
                else
                {
                    _inventoryTcs = null;
                    retryCts = _helloRetryCts;
                    _helloRetryCts = null;
                }
            }

            if (retryCts is not null)
            {
                try { retryCts.Cancel(); } catch { }
                retryCts.Dispose();
            }

            invTcs?.TrySetResult(allItems);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to parse inventory items from {Source}", source);
            TaskCompletionSource<List<CSOEconItem>>? invTcs;
            lock (_stateLock)
                invTcs = _inventoryTcs;
            invTcs?.TrySetException(ex);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _ = DisconnectAsync();
        try
        {
            _casketLock.Dispose();
        }
        catch
        {
        }
    }
}
