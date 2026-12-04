using Microsoft.Extensions.Logging;
using ProtoBuf;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using SIV.Domain.Enums;
using SIV.Infrastructure.Protos;
using SteamKit2;
using SteamKit2.GC;
using SteamKit2.Internal;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SIV.Infrastructure.Steam.GC;

public sealed partial class CS2GCService : IGCService, IDisposable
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
    private const long MaxWebApiInventoryPageBytes = 20L * 1024 * 1024;
    private const long MaxWebApiCountBytes = 256 * 1024;
    private const long MaxMarketIconResponseBytes = 1024 * 1024;
    private static readonly TimeSpan HelloRetryInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan GcRequestTimeout = TimeSpan.FromSeconds(90);

    private readonly SteamConnectionService _connection;
    private readonly SteamWebSession _webSession;
    private readonly ILogger<CS2GCService> _logger;
    private readonly IItemDefinitionProvider? _itemDefs;
    private readonly ISteamMarketRateLimiter? _rateLimiter;
    private readonly SemaphoreSlim _casketLock = new(1, 1);
    private readonly object _stateLock = new();
    private TaskCompletionSource<List<CSOEconItem>>? _inventoryTcs;
    private TaskCompletionSource<List<CSOEconItem>>? _casketTcs;
    private readonly List<CSOEconItem> _pendingCasketItems = [];
    private IDisposable? _gcSubscription;
    private CancellationTokenSource? _helloRetryCts;

    public uint AppId => CS2GameDefinition.CS2AppId;
    public bool IsConnected { get; private set; }

    public CS2GCService(
        SteamConnectionService connection,
        SteamWebSession webSession,
        ILogger<CS2GCService> logger,
        IItemDefinitionProvider? itemDefs = null,
        ISteamMarketRateLimiter? rateLimiter = null)
    {
        _connection = connection;
        _webSession = webSession;
        _logger = logger;
        _itemDefs = itemDefs;
        _rateLimiter = rateLimiter;
    }

    private List<CSOEconItem>? _cachedItems;
    private List<CSOEconItem>? _allRawItems;
    private Dictionary<string, WebApiItemData>? _webApiByMarketHashName;
    private Dictionary<string, WebApiItemData>? _webApiByBaseName;

    private record WebApiItemData(string IconUrl, bool Tradable, bool Marketable, bool CanFetchMarketPrice, bool IsTemporaryTradeLock, string? MarketHashName = null);

    public Task ConnectAsync(CancellationToken ct = default)
    {
        if (IsConnected)
        {
            _logger.LogInformation("CS2 Game Coordinator is already connected");
            return Task.CompletedTask;
        }

        _logger.LogInformation("Connecting to CS2 Game Coordinator");
        lock (_stateLock)
        {
            _cachedItems = null;
            _allRawItems = null;
        }
        _gcSubscription?.Dispose();
        _gcSubscription = _connection.CallbackManager.Subscribe<SteamGameCoordinator.MessageCallback>(OnGCMessage);

        if (_connection.IsPlayingBlocked)
        {
            _gcSubscription.Dispose();
            _gcSubscription = null;

            var message = _connection.BlockingAppId is uint appId
                ? $"Steam reports that game playing is currently blocked by another client session (AppId={appId})."
                : "Steam reports that game playing is currently blocked by another client session.";

            _logger.LogWarning(message);
            throw new InvalidOperationException(message);
        }

        var playGame = new ClientMsgProtobuf<CMsgClientGamesPlayed>(EMsg.ClientGamesPlayed);
        playGame.Body.games_played.Add(new CMsgClientGamesPlayed.GamePlayed { game_id = CS2GameDefinition.CS2AppId });
        _connection.Client.Send(playGame);

        IsConnected = true;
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
            _allRawItems = null;
            _cachedItems = null;
            _webApiByMarketHashName = null;
            _webApiByBaseName = null;
            IsConnected = false;
        }

        try { retryCts?.Cancel(); } catch { }
        retryCts?.Dispose();

        var disconnectEx = new OperationCanceledException("Disconnected from CS2 Game Coordinator.");
        invTcs?.TrySetException(disconnectEx);
        casketTcs?.TrySetException(disconnectEx);

        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<InventoryItem>> RequestInventoryAsync(CancellationToken ct = default)
    {
        _logger.LogInformation("Requesting CS2 inventory via GC");

        List<CSOEconItem>? cached;
        lock (_stateLock)
        {
            cached = _cachedItems;
            _cachedItems = null;
        }

        if (cached != null)
        {
            await EnsureIconsLoadedAsync(ct).ConfigureAwait(false);
            var inventoryItems = cached.Where(i => !IsContainedInCasket(i)).Select(MapToInventoryItem).ToList();
            ApplyAcquiredOrder(inventoryItems);
            _logger.LogInformation("Using cached items: {Total} total, {Filtered} in inventory ({Excluded} casket-contained excluded)",
                cached.Count, inventoryItems.Count, cached.Count - inventoryItems.Count);
            await EnrichFromWebApiAsync(inventoryItems, ct).ConfigureAwait(false);
            return inventoryItems;
        }

        var tcs = new TaskCompletionSource<List<CSOEconItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_stateLock)
        {
            _inventoryTcs = tcs;
            _helloRetryCts?.Cancel();
            _helloRetryCts?.Dispose();
            _helloRetryCts = retryCts;
        }

        _ = SendGCHelloWithRetriesAsync(tcs, retryCts.Token);

        try
        {
            var items = await tcs.Task.WaitAsync(GcRequestTimeout, ct).ConfigureAwait(false);
            await EnsureIconsLoadedAsync(ct).ConfigureAwait(false);
            var inventoryItems = items.Where(i => !IsContainedInCasket(i)).Select(MapToInventoryItem).ToList();
            ApplyAcquiredOrder(inventoryItems);
            _logger.LogInformation("Received {Total} items from GC, {Filtered} in inventory ({Excluded} casket-contained excluded)",
                items.Count, inventoryItems.Count, items.Count - inventoryItems.Count);
            await EnrichFromWebApiAsync(inventoryItems, ct).ConfigureAwait(false);
            return inventoryItems;
        }
        catch (TimeoutException ex)
        {
            _logger.LogError(ex, "Timed out waiting for CS2 inventory welcome after {TimeoutSeconds}s", GcRequestTimeout.TotalSeconds);
            throw new TimeoutException("Timed out waiting for the CS2 Game Coordinator inventory response.", ex);
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_inventoryTcs, tcs))
                    _inventoryTcs = null;
                if (ReferenceEquals(_helloRetryCts, retryCts))
                    _helloRetryCts = null;
            }
            try { retryCts.Cancel(); } catch { }
            retryCts.Dispose();
        }
    }

    public async Task<IReadOnlyList<InventoryItem>> RequestCasketContentsAsync(ulong casketId, bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!forceRefresh)
        {
            List<CSOEconItem>? cachedCasketItems = null;
            lock (_stateLock)
            {
                if (_allRawItems is { Count: > 0 })
                {
                    cachedCasketItems = _allRawItems
                        .Where(i => IsContainedInCasket(i) && GetCasketIdFromAttributes(i) == casketId)
                        .ToList();
                }
            }

            if (cachedCasketItems is { Count: > 0 })
            {
                _logger.LogInformation(
                    "Found {Count} items for CasketId={CasketId} already in SO cache, skipping GC request",
                    cachedCasketItems.Count, casketId);
                await EnsureIconsLoadedAsync(ct).ConfigureAwait(false);
                return MapAndEnrichCasketItems(cachedCasketItems, casketId);
            }
        }

        await _casketLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh)
            {
                List<CSOEconItem>? cachedAfterWait = null;
                lock (_stateLock)
                {
                    if (_allRawItems is { Count: > 0 })
                    {
                        cachedAfterWait = _allRawItems
                            .Where(i => IsContainedInCasket(i) && GetCasketIdFromAttributes(i) == casketId)
                            .ToList();
                    }
                }

                if (cachedAfterWait is { Count: > 0 })
                {
                    await EnsureIconsLoadedAsync(ct).ConfigureAwait(false);
                    return MapAndEnrichCasketItems(cachedAfterWait, casketId);
                }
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
                    if (_allRawItems is not null)
                    {
                        _allRawItems.RemoveAll(i => IsContainedInCasket(i) && GetCasketIdFromAttributes(i) == casketId);
                        _allRawItems.AddRange(items);
                    }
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
            _casketLock.Release();
        }
    }

    private Task EnsureIconsLoadedAsync(CancellationToken ct)
        => _itemDefs is CS2ItemDefinitionProvider cs2Defs
            ? cs2Defs.EnsureIconsLoadedAsync(ct)
            : Task.CompletedTask;

    private List<InventoryItem> MapAndEnrichCasketItems(List<CSOEconItem> items, ulong casketId)
    {
        var nonTradableIds = new HashSet<ulong>();
        var casketMapped = new List<InventoryItem>(items.Count);
        foreach (var raw in items)
        {
            if (HasCannotTradeAttribute(raw))
                nonTradableIds.Add(raw.Id);
            var mapped = MapToInventoryItem(raw);
            mapped.ContainedInCasketId = casketId;
            casketMapped.Add(mapped);
        }
        ApplyAcquiredOrder(casketMapped);
        EnrichItemsFromCachedWebApi(casketMapped, nonTradableIds);
        return casketMapped;
    }

    private async Task SendGCHelloWithRetriesAsync(TaskCompletionSource<List<CSOEconItem>> targetTcs, CancellationToken ct)
    {
        try
        {
            for (int attempt = 0; attempt < MaxHelloRetries; attempt++)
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
    }

    private void SendGCHello()
    {
        var gcVersion = CS2ItemsGameSchema.GetCachedClientVersion(CS2GcHelloVersion);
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
            rawEmsg,
            emsg,
            cb.IsProto,
            cb.AppID);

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
                gameData.StoreItemHash,
                gameData.GsCookieId,
                gameData.UniqueId);
        }

        CompleteInventoryRequest(welcome.Body.Outofdate_Subscribed_Caches, "GC welcome");
    }

    private void HandleClientConnectionStatus(IPacketGCMsg packetMsg)
    {
        try
        {
            var msg = new ClientGCMsgProtobuf<CMsgConnectionStatus>(packetMsg);
            var status = msg.Body.Status;
            _logger.LogInformation(
                "GC connection status received: Status={Status}, QueuePosition={QueuePos}, WaitSeconds={Wait}",
                status, msg.Body.QueuePosition, msg.Body.WaitSeconds);

            // Status 0=HAVE_SESSION, 2=NO_SESSION, 3=IN_QUEUE — retries handle all cases.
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
                msg.Body.Request,
                string.Join(", ", msg.Body.ItemId));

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
                var item = ParseEconItem(msg.Body.ObjectData);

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
                    _logger.LogDebug(
                        "Casket item received via SO update: ItemId={Id}, DefIndex={DefIndex}",
                        item.Id, item.DefIndex);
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

            _logger.LogInformation(
                "Treating GC message {EMsg} as casket SO cache with {Count} object groups",
                emsg, cache.Body.Objects.Count);

            var items = new List<CSOEconItem>();
            foreach (var obj in cache.Body.Objects)
            {
                if (obj.TypeId != CSOTypeEconItem) continue;
                foreach (var data in obj.ObjectData)
                    items.Add(ParseEconItem(data));
            }

            if (items.Count > 0)
            {
                _logger.LogInformation("Parsed {Count} casket items from GC message {EMsg}", items.Count, emsg);
                TaskCompletionSource<List<CSOEconItem>>? tcs;
                lock (_stateLock)
                {
                    tcs = _casketTcs;
                }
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
            fatal.Body.ErrorCode,
            fatal.Body.Message,
            fatal.Body.Country);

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
            {
                return false;
            }

            _logger.LogInformation(
                "Treating GC message {EMsg} as subscribed cache fallback with {Count} object groups",
                emsg,
                cache.Body.Objects.Count);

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
                    {
                        allItems.Add(ParseEconItem(data));
                    }
                }
            }

            _logger.LogInformation("Parsed {Count} items from {Source}", allItems.Count, source);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Distinct econ attribute ids from {Source}: {Ids}",
                    source, string.Join(", ", allItems.SelectMany(i => i.Attribute).Select(a => a.DefIndex).Distinct().OrderBy(i => i)));
            }

            TaskCompletionSource<List<CSOEconItem>>? invTcs;
            lock (_stateLock)
            {
                _allRawItems = allItems;
                invTcs = _inventoryTcs;
                if (invTcs is null)
                    _cachedItems = allItems;
            }

            invTcs?.TrySetResult(allItems);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to parse inventory items from {Source}", source);
            TaskCompletionSource<List<CSOEconItem>>? invTcs;
            lock (_stateLock)
            {
                invTcs = _inventoryTcs;
            }
            invTcs?.TrySetException(ex);
        }
    }

    internal InventoryItem MapToInventoryItem(CSOEconItem proto)
    {
        float paintWear = 0;
        int paintSeed = 0;
        int paintIndex = 0;
        int casketItemCount = 0;
        bool isCasket = false;
        bool isTemporaryTradeLock = false;
        bool hadTradeLockAttribute = false;
        bool hasKillEater = false;
        bool cannotTrade = false;
        DateTimeOffset? tradeLockExpiresAt = null;
        int? graffitiUsesRemaining = null;
        int graffitiTintId = 0;
        StickerBuilder[]? stickerSlots = null;
        KeychainBuilder? keychain = null;

        foreach (var attr in proto.Attribute)
        {
            if (TryMapStickerAttribute(attr, ref stickerSlots))
                continue;

            switch (attr.DefIndex)
            {
                case 2:
                    if (ReadAttributeInt32(attr) != 0)
                        cannotTrade = true;
                    break;
                case 6:
                    paintIndex = (int)ReadAttributeFloat(attr);
                    break;
                case 8:
                    paintWear = ReadAttributeFloat(attr);
                    break;
                case 7:
                    paintSeed = (int)ReadAttributeFloat(attr);
                    break;
                case 80:
                    hasKillEater = true;
                    break;
                case 270:
                    casketItemCount = ReadAttributeInt32(attr);
                    isCasket = true;
                    break;
                case 299:
                    (keychain ??= new KeychainBuilder()).KeychainId = ReadAttributeInt32(attr);
                    break;
                case 300:
                    (keychain ??= new KeychainBuilder()).OffsetX = ReadAttributeFloat(attr);
                    break;
                case 301:
                    (keychain ??= new KeychainBuilder()).OffsetY = ReadAttributeFloat(attr);
                    break;
                case 302:
                    (keychain ??= new KeychainBuilder()).OffsetZ = ReadAttributeFloat(attr);
                    break;
                case 306:
                    (keychain ??= new KeychainBuilder()).Seed = ReadAttributeInt32(attr);
                    break;
                case 314:
                    (keychain ??= new KeychainBuilder()).HighlightId = ReadAttributeInt32(attr);
                    break;
                case 321:
                    (keychain ??= new KeychainBuilder()).StickerId = ReadAttributeInt32(attr);
                    break;
                case 322:
                    keychain ??= new KeychainBuilder();
                    if (keychain.KeychainId <= 0)
                        keychain.KeychainId = ReadAttributeInt32(attr);
                    break;
                case 75:
                case 312:
                    var tradableAfterSec = (long)(uint)ReadAttributeInt32(attr);
                    hadTradeLockAttribute = true;
                    if (tradableAfterSec > DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                    {
                        isTemporaryTradeLock = true;
                        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(tradableAfterSec);
                        if (tradeLockExpiresAt is null || expiresAt > tradeLockExpiresAt.Value)
                            tradeLockExpiresAt = expiresAt;
                    }
                    break;
                case 232:
                    graffitiUsesRemaining = ReadAttributeInt32(attr);
                    break;
                case 233:
                    graffitiTintId = ReadAttributeInt32(attr);
                    break;
            }
        }

        var defIndex = (uint)proto.DefIndex;
        var baseName = _itemDefs?.GetItemName(defIndex) ?? $"Item #{defIndex}";
        string skinName;

        var stickerKitId = stickerSlots?[0]?.StickerId ?? 0;
        var itemStickerKitId = IsStickerTypeItem(defIndex) ? stickerKitId : 0;
        var attachedKeychainId = keychain?.KeychainId ?? 0;
        var itemKeychainId = defIndex == 1355 ? attachedKeychainId : 0;
        if (itemKeychainId > 0)
            skinName = _itemDefs?.GetKeychainName(itemKeychainId) ?? $"#{itemKeychainId}";
        else if (paintIndex == 0 && itemStickerKitId > 0)
            skinName = _itemDefs?.GetStickerKitName(itemStickerKitId) ?? $"#{itemStickerKitId}";
        else
            skinName = _itemDefs?.GetPaintKitName(paintIndex) ?? string.Empty;

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Item {Id}: DefIndex={DefIndex}, PaintIndex={PaintIndex}, StickerKit={StickerKit}, KeychainId={KeychainId}, SkinName='{SkinName}', BaseName='{BaseName}'",
                proto.Id, defIndex, paintIndex, stickerKitId, attachedKeychainId, skinName, baseName);
        }

        var effectiveQuality = (hasKillEater && proto.Quality != 12) ? 9 : proto.Quality;
        var marketHashName = _itemDefs is CS2ItemDefinitionProvider cs2Defs
            ? cs2Defs.GetMarketHashName(defIndex, paintIndex, paintWear, itemStickerKitId, itemKeychainId, graffitiTintId, effectiveQuality) ?? string.Empty
            : _itemDefs?.GetMarketHashName(defIndex, paintIndex, paintWear, itemStickerKitId, itemKeychainId, graffitiTintId) ?? string.Empty;
        var itemName = BuildDisplayName(baseName, skinName);
        var resolvedStickers = stickerSlots is not null && CanHaveStickers(defIndex, paintIndex) ? ResolveStickers(stickerSlots) : [];
        var resolvedKeychain = keychain is not null ? ResolveKeychain(keychain) : null;
        var isNonMarketable = cannotTrade || IsItemNonMarketable(defIndex, paintIndex, effectiveQuality, isCasket);

        return new InventoryItem
        {
            Id = proto.Id,
            OriginalId = proto.OriginalId,
            InventoryPosition = proto.Inventory,
            DefIndex = defIndex,
            BaseName = baseName,
            CustomName = proto.CustomName ?? string.Empty,
            CustomDescription = proto.CustomDesc ?? string.Empty,
            Quality = effectiveQuality,
            Rarity = (ItemRarity)proto.Rarity,
            Exterior = GetExterior(paintWear),
            PaintIndex = paintIndex,
            SkinName = skinName,
            PaintWear = paintWear,
            PaintSeed = paintSeed,
            Stickers = resolvedStickers,
            Keychain = resolvedKeychain,
            IsCasket = isCasket,
            CasketItemCount = casketItemCount,
            IconUrl = _itemDefs?.GetItemIconPath(defIndex, paintIndex, itemStickerKitId, itemKeychainId, graffitiTintId) ?? string.Empty,
            Name = itemName,
            GroupKey = BuildGroupKey(defIndex, paintIndex, paintWear, isCasket, stickerKitId, itemKeychainId, effectiveQuality, graffitiTintId),
            MarketHashName = string.IsNullOrWhiteSpace(marketHashName) ? BuildDisplayName(baseName, skinName) : marketHashName,
            Tradable = false,
            Marketable = false,
            IsTemporaryTradeLock = isTemporaryTradeLock,
            TradeLockExpiresAt = tradeLockExpiresAt,
            CanFetchMarketPrice = !isNonMarketable && hadTradeLockAttribute,
            IsGraffiti = defIndex is 1348 or 1349,
            GraffitiUsesRemaining = graffitiUsesRemaining,
            GraffitiTintId = graffitiTintId,
            RarityColor = _itemDefs?.GetRarityColor(proto.Rarity) ?? string.Empty,
            QualityColor = _itemDefs?.GetQualityColor(effectiveQuality) ?? string.Empty,
            Origin = (int)proto.Origin
        };
    }

    private static void ApplyAcquiredOrder(List<InventoryItem> items)
    {
        var rankedItems = items
            .Select((item, index) => new { item, index })
            .OrderByDescending(x => GetNewestRank(x.item))
            .ThenBy(x => x.index)
            .ToList();

        for (var i = 0; i < rankedItems.Count; i++)
            rankedItems[i].item.AcquiredOrder = rankedItems.Count - i;
    }

    private static ulong GetNewestRank(InventoryItem item)
    {
        var assetRank = Math.Max(item.Id, item.OriginalId);
        if (assetRank > 0)
            return assetRank;

        return item.InventoryPosition;
    }

    private async Task EnrichFromWebApiAsync(List<InventoryItem> items, CancellationToken ct)
    {
        var steamId64 = _connection.SteamId?.ConvertToUInt64();
        if (steamId64 is null)
            return;

        try
        {
            var (byAssetId, byMarketHashName, byBaseName) = await FetchWebApiInventoryDataAsync(steamId64.Value, ct).ConfigureAwait(false);
            _webApiByMarketHashName = byMarketHashName;
            _webApiByBaseName = byBaseName;

            if (_itemDefs is not null)
            {
                var iconCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (mhn, data) in byMarketHashName)
                {
                    if (!string.IsNullOrEmpty(data.IconUrl))
                        iconCache.TryAdd(mhn, data.IconUrl);
                }
                foreach (var (baseName, data) in byBaseName)
                {
                    if (!string.IsNullOrEmpty(data.IconUrl))
                        iconCache.TryAdd(baseName, data.IconUrl);
                }
                _itemDefs.PopulateIconCache(iconCache);
            }

            var enrichedIcons = 0;
            var enrichedFlags = 0;
            var unmatchedCount = 0;
            foreach (var item in items)
            {
                var resolved = ResolveWebApiData(item, byAssetId);
                if (resolved is null)
                {
                    unmatchedCount++;
                    continue;
                }

                var (data, isExactMatch) = resolved.Value;
                if (isExactMatch && !string.IsNullOrWhiteSpace(data.MarketHashName))
                {
                    item.MarketHashName = data.MarketHashName;
                }

                if (!string.IsNullOrEmpty(data.IconUrl))
                {
                    item.IconUrl = data.IconUrl;
                    enrichedIcons++;
                }
                item.Tradable = data.Tradable;
                item.Marketable = data.Marketable;
                item.CanFetchMarketPrice = !IsItemNonMarketable(item.DefIndex, item.PaintIndex, item.Quality, item.IsCasket)
                    && (item.CanFetchMarketPrice || data.CanFetchMarketPrice);
                item.IsTemporaryTradeLock = item.IsTemporaryTradeLock || data.IsTemporaryTradeLock;
                enrichedFlags++;
            }

            ShareIconsByDefIndex(items);

            _logger.LogInformation(
                "Enriched {Icons} icons and {Flags}/{Total} tradable/marketable flags from Steam web API ({Unmatched} unmatched)",
                enrichedIcons, enrichedFlags, items.Count, unmatchedCount);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enrich from Steam web API — icons and flags may be inaccurate");
        }
    }

    private void EnrichItemsFromCachedWebApi(List<InventoryItem> items, HashSet<ulong>? nonTradableIds = null)
    {
        var enriched = 0;
        var defaulted = 0;
        foreach (var item in items)
        {
            var isNonMarketable = (nonTradableIds?.Contains(item.Id) == true)
                || IsItemNonMarketable(item.DefIndex, item.PaintIndex, item.Quality, item.IsCasket);

            if (string.IsNullOrEmpty(item.MarketHashName))
            {
                if (isNonMarketable)
                    item.CanFetchMarketPrice = false;
                continue;
            }

            var resolved = ResolveWebApiData(item);
            if (resolved is not null)
            {
                var (data, isExactMatch) = resolved.Value;
                if (isExactMatch && !string.IsNullOrWhiteSpace(data.MarketHashName))
                    item.MarketHashName = data.MarketHashName;

                if (!string.IsNullOrEmpty(data.IconUrl))
                    item.IconUrl = data.IconUrl;
                item.Tradable = data.Tradable;
                item.Marketable = data.Marketable;
                item.CanFetchMarketPrice = !isNonMarketable && (item.CanFetchMarketPrice || data.CanFetchMarketPrice);
                item.IsTemporaryTradeLock = item.IsTemporaryTradeLock || data.IsTemporaryTradeLock;
                enriched++;
            }
            else
            {
                item.Marketable = false;
                item.Tradable = false;
                item.CanFetchMarketPrice = !isNonMarketable && !string.IsNullOrWhiteSpace(item.MarketHashName);
                item.IsTemporaryTradeLock = false;
                defaulted++;
            }
        }

        ShareIconsByDefIndex(items);

        if (enriched > 0 || defaulted > 0)
            _logger.LogInformation("Enriched {Enriched} casket items from cached web API data, {Defaulted} defaulted to price-fetchable by market hash", enriched, defaulted);
    }

    private (WebApiItemData Data, bool IsExactMatch)? ResolveWebApiData(InventoryItem item, Dictionary<ulong, WebApiItemData>? byAssetId = null)
    {
        if (byAssetId is not null && byAssetId.TryGetValue(item.Id, out var assetData))
            return (assetData, true);

        if (byAssetId is not null && item.OriginalId != item.Id && byAssetId.TryGetValue(item.OriginalId, out var origData))
            return (origData, true);

        if (!string.IsNullOrEmpty(item.MarketHashName))
        {
            if (_webApiByMarketHashName?.TryGetValue(item.MarketHashName, out var nameData) == true)
                return (nameData, true);

            var baseName = StripExterior(item.MarketHashName);
            if (_webApiByBaseName?.TryGetValue(baseName, out var baseData) == true)
                return (baseData, false);

            var genericBase = StripTrailingParenthetical(item.MarketHashName);
            if (genericBase != item.MarketHashName && _webApiByBaseName?.TryGetValue(genericBase, out var genericData) == true)
                return (genericData, false);
        }

        return null;
    }

    private static string StripExterior(string marketHashName)
    {
        ReadOnlySpan<string> exteriors =
        [
            " (Factory New)", " (Minimal Wear)", " (Field-Tested)",
            " (Well-Worn)", " (Battle-Scarred)"
        ];
        foreach (var ext in exteriors)
        {
            if (marketHashName.EndsWith(ext, StringComparison.Ordinal))
                return marketHashName[..^ext.Length];
        }
        return marketHashName;
    }

    private static string StripTrailingParenthetical(string value)
    {
        var idx = value.LastIndexOf(" (", StringComparison.Ordinal);
        if (idx > 0 && value.EndsWith(')'))
            return value[..idx];
        return value;
    }

    private async Task<(Dictionary<ulong, WebApiItemData> ByAssetId, Dictionary<string, WebApiItemData> ByMarketHashName, Dictionary<string, WebApiItemData> ByBaseName)> FetchWebApiInventoryDataAsync(ulong steamId64, CancellationToken ct)
    {
        var byAssetId = new Dictionary<ulong, WebApiItemData>();
        var byMarketHashName = new Dictionary<string, WebApiItemData>(StringComparer.OrdinalIgnoreCase);
        var byBaseName = new Dictionary<string, WebApiItemData>(StringComparer.OrdinalIgnoreCase);

        await _webSession.EnsureAuthenticatedAsync(ct).ConfigureAwait(false);
        var http = _webSession.Client;

        string? lastAssetId = null;
        var pageCount = 0;
        const int maxPages = 20;

        do
        {
            var url = $"https://steamcommunity.com/inventory/{steamId64}/{CS2GameDefinition.CS2AppId}/2?l=english&count=2000";
            if (lastAssetId is not null)
                url += $"&start_assetid={lastAssetId}";

            var json = await BoundedHttpReader.GetStringBoundedAsync(http, url, MaxWebApiInventoryPageBytes, ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("success", out var success) || success.GetInt32() != 1)
                break;

            var descMap = new Dictionary<string, WebApiItemData>(StringComparer.Ordinal);
            if (root.TryGetProperty("descriptions", out var descriptions))
            {
                ExtractStickerIconsFromDescriptions(descriptions);

                foreach (var desc in descriptions.EnumerateArray())
                {
                    var classid = desc.TryGetProperty("classid", out var c) ? c.GetString() : null;
                    var instanceid = desc.TryGetProperty("instanceid", out var i) ? i.GetString() ?? "0" : "0";
                    string? iconUrl = null;
                    if (desc.TryGetProperty("icon_url_large", out var large))
                        iconUrl = large.GetString();
                    if (string.IsNullOrEmpty(iconUrl) && desc.TryGetProperty("icon_url", out var small))
                        iconUrl = small.GetString();

                    var tradable = desc.TryGetProperty("tradable", out var t) && t.GetInt32() == 1;
                    var marketable = desc.TryGetProperty("marketable", out var m) && m.GetInt32() == 1;
                    var marketHashName = desc.TryGetProperty("market_hash_name", out var mhn) ? mhn.GetString() : null;
                    var hasMarketListing = HasMarketListingCapability(desc);
                    var hasTemporaryAvailability = HasTemporaryMarketAvailabilityHint(desc);
                    var hasTemporaryHint = hasMarketListing || hasTemporaryAvailability;
                    var canFetchMarketPrice = marketable || hasTemporaryHint;
                    var isTemporaryTradeLock = !tradable && !marketable && hasTemporaryHint;

                    if (classid is not null)
                    {
                        var data = new WebApiItemData(iconUrl ?? string.Empty, tradable, marketable, canFetchMarketPrice, isTemporaryTradeLock, marketHashName);
                        descMap[$"{classid}_{instanceid}"] = data;
                        if (!string.IsNullOrEmpty(marketHashName))
                        {
                            if (byMarketHashName.TryGetValue(marketHashName, out var existingByName))
                                byMarketHashName[marketHashName] = MergeWebApiItemData(existingByName, data);
                            else
                                byMarketHashName[marketHashName] = data;

                            var baseName = StripExterior(marketHashName);
                            if (baseName != marketHashName)
                            {
                                if (byBaseName.TryGetValue(baseName, out var existingByBaseName))
                                    byBaseName[baseName] = MergeWebApiItemData(existingByBaseName, data);
                                else
                                    byBaseName[baseName] = data;
                            }
                            else
                            {
                                var genericBase = StripTrailingParenthetical(marketHashName);
                                if (genericBase != marketHashName)
                                    byBaseName.TryAdd(genericBase, data);
                            }
                        }
                    }
                }
            }

            lastAssetId = null;
            if (root.TryGetProperty("assets", out var assets))
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var assetIdStr = asset.TryGetProperty("assetid", out var a) ? a.GetString() : null;
                    var classid = asset.TryGetProperty("classid", out var c2) ? c2.GetString() : null;
                    var instanceid = asset.TryGetProperty("instanceid", out var i2) ? i2.GetString() ?? "0" : "0";

                    if (assetIdStr is not null && ulong.TryParse(assetIdStr, NumberStyles.None, CultureInfo.InvariantCulture, out var assetId))
                    {
                        lastAssetId = assetId.ToString(CultureInfo.InvariantCulture);

                        if (classid is not null && descMap.TryGetValue($"{classid}_{instanceid}", out var data))
                            byAssetId[assetId] = data;
                    }
                }
            }

            if (!root.TryGetProperty("more_items", out var more) || more.GetInt32() != 1 || lastAssetId is null)
                break;

            pageCount++;
        }
        while (pageCount < maxPages);

        _logger.LogInformation("Fetched {AssetCount} asset entries and {NameCount} unique descriptions from Steam inventory web API",
            byAssetId.Count, byMarketHashName.Count);
        return (byAssetId, byMarketHashName, byBaseName);
    }

    private static bool HasMarketListingCapability(JsonElement desc)
    {
        return HasMarketListingAction(desc, "market_actions")
            || HasMarketListingAction(desc, "actions");
    }

    private static bool HasMarketListingAction(JsonElement desc, string propertyName)
    {
        if (!desc.TryGetProperty(propertyName, out var actions) || actions.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var action in actions.EnumerateArray())
        {
            if (!action.TryGetProperty("link", out var link) || link.ValueKind != JsonValueKind.String)
                continue;

            var url = link.GetString();
            if (!string.IsNullOrWhiteSpace(url)
                && url.Contains("/market/listings/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasTemporaryMarketAvailabilityHint(JsonElement desc)
    {
        if (HasDescriptionContaining(desc, "owner_descriptions", "trade-protected")
            || HasDescriptionContaining(desc, "descriptions", "trade-protected"))
            return true;

        if (!HasNonZeroMarketRestriction(desc))
            return false;

        return HasAvailabilityText(desc, "owner_descriptions")
            || HasAvailabilityText(desc, "descriptions");
    }

    private static bool HasNonZeroMarketRestriction(JsonElement desc)
    {
        if (!desc.TryGetProperty("market_tradable_restriction", out var restriction))
            return false;

        if (restriction.ValueKind == JsonValueKind.Number)
            return restriction.TryGetInt32(out var value) && value > 0;

        return restriction.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(restriction.GetString());
    }

    private static bool HasAvailabilityText(JsonElement desc, string propertyName)
    {
        if (!desc.TryGetProperty(propertyName, out var descriptions) || descriptions.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var entry in descriptions.EnumerateArray())
        {
            if (!entry.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.String)
                continue;

            var text = value.GetString();
            if (string.IsNullOrWhiteSpace(text))
                continue;

            if (text.Contains("Tradable After", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Marketable After", StringComparison.OrdinalIgnoreCase)
                || text.Contains("can be traded after", StringComparison.OrdinalIgnoreCase)
                || text.Contains("can be marketed after", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasDescriptionContaining(JsonElement desc, string propertyName, string keyword)
    {
        if (!desc.TryGetProperty(propertyName, out var descriptions) || descriptions.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var entry in descriptions.EnumerateArray())
        {
            if (!entry.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.String)
                continue;

            var text = value.GetString();
            if (!string.IsNullOrWhiteSpace(text)
                && text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static void ShareIconsByDefIndex(List<InventoryItem> items)
    {
        var iconByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (string.IsNullOrEmpty(item.IconUrl))
                continue;

            var key = BuildIconShareKey(item);
            if (key is not null)
                iconByKey.TryAdd(key, item.IconUrl);
        }

        foreach (var item in items)
        {
            if (!string.IsNullOrEmpty(item.IconUrl))
                continue;

            var key = BuildIconShareKey(item);
            if (key is not null && iconByKey.TryGetValue(key, out var sharedIcon))
                item.IconUrl = sharedIcon;
        }
    }

    private static string? BuildIconShareKey(InventoryItem item)
    {
        if (item.DefIndex is 1209 or 1348 or 1349 or 1355 || item.IsGraffiti)
        {
            return !string.IsNullOrWhiteSpace(item.MarketHashName)
                ? $"mhn:{item.MarketHashName}"
                : null;
        }

        if (item.PaintIndex > 0)
            return $"skin:{item.DefIndex}:{item.PaintIndex}";

        return $"def:{item.DefIndex}";
    }

    private static WebApiItemData MergeWebApiItemData(WebApiItemData existing, WebApiItemData candidate)
    {
        var iconUrl = !string.IsNullOrWhiteSpace(existing.IconUrl) ? existing.IconUrl : candidate.IconUrl;
        var mhn = !string.IsNullOrWhiteSpace(existing.MarketHashName) ? existing.MarketHashName : candidate.MarketHashName;
        return new WebApiItemData(
            iconUrl,
            existing.Tradable || candidate.Tradable,
            existing.Marketable || candidate.Marketable,
            existing.CanFetchMarketPrice || candidate.CanFetchMarketPrice,
            existing.IsTemporaryTradeLock || candidate.IsTemporaryTradeLock,
            mhn);
    }

    public async Task<int?> GetInventoryCountAsync(CancellationToken ct = default)
    {
        var steamId64 = _connection.SteamId?.ConvertToUInt64();
        if (steamId64 is null)
            return null;

        try
        {
            await _webSession.EnsureAuthenticatedAsync(ct).ConfigureAwait(false);
            var url = $"https://steamcommunity.com/inventory/{steamId64}/{CS2GameDefinition.CS2AppId}/2?l=english&count=1";
            var json = await BoundedHttpReader.GetStringBoundedAsync(_webSession.Client, url, MaxWebApiCountBytes, ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("total_inventory_count", out var count))
                return count.GetInt32();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch inventory count from Steam web API");
        }

        return null;
    }

    public async Task FetchIconsFromMarketAsync(IReadOnlyList<string> marketHashNames, CancellationToken ct = default)
    {
        if (_itemDefs is null || marketHashNames.Count == 0)
            return;

        if (_rateLimiter?.IsCircuitOpen == true)
            return;

        var pending = marketHashNames
            .Where(mhn => !string.IsNullOrWhiteSpace(mhn) && _itemDefs.ResolveIconHash(mhn) is null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (pending.Count == 0)
            return;

        _logger.LogInformation("Fetching icons from Steam Market for {Count} items (throttled)", pending.Count);

        await _webSession.EnsureAuthenticatedAsync(ct).ConfigureAwait(false);

        for (var i = 0; i < pending.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (_rateLimiter?.IsCircuitOpen == true)
                break;

            var mhn = pending[i];
            if (_itemDefs.ResolveIconHash(mhn) is not null)
                continue;

            try
            {
                if (_rateLimiter is not null)
                    await _rateLimiter.WaitAsync(ct).ConfigureAwait(false);
                else if (i > 0)
                    await Task.Delay(TimeSpan.FromMilliseconds(1500), ct).ConfigureAwait(false);

                var (iconUrl, throttled) = await FetchMarketIconAsync(mhn, ct).ConfigureAwait(false);
                if (throttled)
                    break;

                if (!string.IsNullOrEmpty(iconUrl))
                {
                    _itemDefs.PopulateIconCache(
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [mhn] = iconUrl });
                    _logger.LogDebug("Resolved icon from market for '{MHN}'", mhn);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to fetch market icon for '{MHN}'", mhn);
            }
        }
    }

    private async Task<(string? IconUrl, bool Throttled)> FetchMarketIconAsync(string mhn, CancellationToken ct)
    {
        var encoded = Uri.EscapeDataString(mhn);
        var listingUrl = $"https://steamcommunity.com/market/listings/{CS2GameDefinition.CS2AppId}/{encoded}";
        var renderUrl = $"{listingUrl}/render/?start=0&count=1&currency=1&language=english";

        using var request = new HttpRequestMessage(HttpMethod.Get, renderUrl);
        request.Headers.TryAddWithoutValidation("Accept", "*/*");
        request.Headers.TryAddWithoutValidation("Referer", listingUrl);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");

        using var response = await _webSession.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            TimeSpan? retryAfter = response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is { } dt ? dt - DateTimeOffset.UtcNow : null);
            _rateLimiter?.ReportThrottled(retryAfter);
            return (null, true);
        }
        if (!response.IsSuccessStatusCode)
            return (null, false);

        var json = await BoundedHttpReader.ReadStringAsync(response.Content, MaxMarketIconResponseBytes, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
            return (null, false);

        // Steam returns HTML when auth cookies are invalid, there are no listings,
        // or the request hits an age/login gate.
        var trimmed = json.AsSpan().TrimStart();
        if (trimmed.Length > 0 && trimmed[0] == '<')
            return (null, false);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("success", out var success)
            || !(success.ValueKind == JsonValueKind.True
                 || (success.ValueKind == JsonValueKind.Number && success.TryGetInt32(out var s) && s == 1)))
            return (null, false);

        _rateLimiter?.ReportSuccess();

        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Object)
            return (null, false);

        if (assets.TryGetProperty(CS2GameDefinition.CS2AppId.ToString(), out var app)
            && app.TryGetProperty("2", out var context)
            && context.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in context.EnumerateObject())
            {
                var icon = prop.Value.TryGetProperty("icon_url_large", out var lg) && lg.ValueKind == JsonValueKind.String
                    ? lg.GetString()
                    : null;
                icon ??= prop.Value.TryGetProperty("icon_url", out var sm) && sm.ValueKind == JsonValueKind.String
                    ? sm.GetString()
                    : null;
                if (!string.IsNullOrEmpty(icon))
                    return (icon, false);
            }
        }

        return (null, false);
    }

    private static ItemExterior GetExterior(float wear) => wear switch
    {
        0 => ItemExterior.None,
        < 0.07f => ItemExterior.FactoryNew,
        < 0.15f => ItemExterior.MinimalWear,
        < 0.38f => ItemExterior.FieldTested,
        < 0.45f => ItemExterior.WellWorn,
        _ => ItemExterior.BattleScarred
    };

    private static string BuildDisplayName(string baseName, string skinName)
    {
        return string.IsNullOrWhiteSpace(skinName)
            ? baseName
            : $"{baseName} | {skinName}";
    }

    internal static string BuildGroupKey(uint defIndex, int paintIndex, float paintWear, bool isCasket, int stickerKitId = 0, int keychainId = 0, int quality = 0, int graffitiTintId = 0)
    {
        if (isCasket)
            return $"casket:{defIndex}";

        return $"{defIndex}:{paintIndex}:{(int)GetExterior(paintWear)}:{stickerKitId}:{keychainId}:{quality}:{graffitiTintId}";
    }

    private bool IsItemNonMarketable(uint defIndex, int paintIndex, int quality, bool isCasket)
    {
        if (_itemDefs is CS2ItemDefinitionProvider cs2Defs)
            return cs2Defs.IsKnownNonMarketable(defIndex, paintIndex, quality, isCasket);

        return isCasket
            || defIndex is 1201 or 1349 or 42 or 59 or (>= 43 and <= 49) or 5028 or 5029
            || (paintIndex == 0 && defIndex is >= 1 and <= 64);
    }

    private static bool HasCannotTradeAttribute(CSOEconItem item)
    {
        foreach (var attr in item.Attribute)
        {
            if (attr.DefIndex == 2 && ReadAttributeInt32(attr) != 0)
                return true;
        }
        return false;
    }

    private List<InventorySticker> ResolveStickers(StickerBuilder[] stickerSlots)
    {
        var stickers = new List<InventorySticker>();

        for (var i = 0; i < stickerSlots.Length; i++)
        {
            var slot = stickerSlots[i];
            if (slot is null || slot.StickerId <= 0)
                continue;

            var name = _itemDefs?.GetStickerKitName(slot.StickerId) ?? $"Sticker #{slot.StickerId}";
            stickers.Add(new InventorySticker
            {
                Slot = slot.Slot,
                StickerId = slot.StickerId,
                Name = name,
                Wear = slot.Wear,
                Scale = slot.Scale,
                Rotation = slot.Rotation,
                OffsetX = slot.OffsetX,
                OffsetY = slot.OffsetY,
                Schema = slot.Schema
            });
        }

        return stickers;
    }

    private InventoryKeychain? ResolveKeychain(KeychainBuilder source)
    {
        if (source.KeychainId <= 0)
            return null;

        return new InventoryKeychain
        {
            KeychainId = source.KeychainId,
            Name = _itemDefs?.GetKeychainName(source.KeychainId) ?? $"Keychain #{source.KeychainId}",
            OffsetX = source.OffsetX,
            OffsetY = source.OffsetY,
            OffsetZ = source.OffsetZ,
            Seed = source.Seed,
            HighlightId = source.HighlightId,
            StickerId = source.StickerId,
            StickerName = source.StickerId > 0
                ? _itemDefs?.GetStickerKitName(source.StickerId) ?? $"Sticker #{source.StickerId}"
                : string.Empty
        };
    }

    private static bool TryMapStickerAttribute(CSOEconItemAttribute attr, ref StickerBuilder[]? stickerSlots)
    {
        var defIndex = attr.DefIndex;

        // Fast-path range check across all 5 CS2 sticker slots (0..4) so non-sticker attributes never loop or allocate.
        if (defIndex is >= 113 and <= 132)
        {
            var offset = (int)(defIndex - 113);
            var slot = offset / 4;
            var field = offset % 4;
            var target = GetOrCreateStickerSlot(ref stickerSlots, slot);
            switch (field)
            {
                case 0: target.StickerId = ReadAttributeInt32(attr); return true;
                case 1: target.Wear = ReadAttributeFloat(attr); return true;
                case 2: target.Scale = ReadAttributeFloat(attr); return true;
                case 3: target.Rotation = ReadAttributeFloat(attr); return true;
            }
        }
        else if (defIndex is >= 278 and <= 287)
        {
            var offset = (int)(defIndex - 278);
            var slot = offset / 2;
            var target = GetOrCreateStickerSlot(ref stickerSlots, slot);
            if ((offset & 1) == 0)
                target.OffsetX = ReadAttributeFloat(attr);
            else
                target.OffsetY = ReadAttributeFloat(attr);
            return true;
        }
        else if (defIndex is >= 290 and <= 294)
        {
            var slot = (int)(defIndex - 290);
            var target = GetOrCreateStickerSlot(ref stickerSlots, slot);
            target.Schema = ReadAttributeInt32(attr);
            return true;
        }

        return false;
    }

    private static StickerBuilder GetOrCreateStickerSlot(ref StickerBuilder[]? stickerSlots, int slot)
    {
        stickerSlots ??= new StickerBuilder[5];
        return stickerSlots[slot] ??= new StickerBuilder(slot);
    }

    private static float ReadAttributeFloat(CSOEconItemAttribute attr)
    {
        if (attr.ValueBytes.Length >= 4)
            return BitConverter.ToSingle(attr.ValueBytes, 0);

        if (attr.Value != 0)
            return BitConverter.Int32BitsToSingle(unchecked((int)attr.Value));

        return 0;
    }

    private static int ReadAttributeInt32(CSOEconItemAttribute attr)
    {
        if (attr.ValueBytes.Length >= 4)
            return (int)BitConverter.ToUInt32(attr.ValueBytes, 0);

        return (int)attr.Value;
    }

    private static bool IsContainedInCasket(CSOEconItem item)
        => item.Attribute.Any(a => a.DefIndex == 272);

    private static ulong GetCasketIdFromAttributes(CSOEconItem item)
    {
        uint low = 0, high = 0;
        foreach (var attr in item.Attribute)
        {
            if (attr.DefIndex == 272)
                low = (uint)ReadAttributeInt32(attr);
            else if (attr.DefIndex == 273)
                high = (uint)ReadAttributeInt32(attr);
        }
        return ((ulong)high << 32) | low;
    }

    private static CSOEconItem ParseEconItem(byte[] payload)
    {
        var item = new CSOEconItem();
        var span = payload.AsSpan();
        var offset = 0;

        while (offset < span.Length)
        {
            var tag = ReadVarint(span, ref offset);
            var field = (int)(tag >> 3);
            var wireType = (int)(tag & 0x7);

            switch (field)
            {
                case 1 when wireType == 0:
                    item.Id = ReadVarint(span, ref offset);
                    break;
                case 2 when wireType == 0:
                    item.AccountId = (uint)ReadVarint(span, ref offset);
                    break;
                case 3 when wireType == 0:
                    item.Inventory = (uint)ReadVarint(span, ref offset);
                    break;
                case 4 when wireType == 0:
                    item.DefIndex = (int)ReadVarint(span, ref offset);
                    break;
                case 5 when wireType == 0:
                    item.Quantity = (uint)ReadVarint(span, ref offset);
                    break;
                case 6 when wireType == 0:
                    item.Level = (uint)ReadVarint(span, ref offset);
                    break;
                case 7 when wireType == 0:
                    item.Quality = (int)ReadVarint(span, ref offset);
                    break;
                case 8 when wireType == 0:
                    item.Flags = (uint)ReadVarint(span, ref offset);
                    break;
                case 9 when wireType == 0:
                    item.Origin = (uint)ReadVarint(span, ref offset);
                    break;
                case 10 when wireType == 2:
                    item.CustomName = Encoding.UTF8.GetString(ReadLengthDelimited(span, ref offset));
                    break;
                case 11 when wireType == 2:
                    item.CustomDesc = Encoding.UTF8.GetString(ReadLengthDelimited(span, ref offset));
                    break;
                case 12 when wireType == 2:
                    item.Attribute.Add(ParseEconItemAttribute(ReadLengthDelimited(span, ref offset)));
                    break;
                case 14 when wireType == 0:
                    item.InUse = ReadVarint(span, ref offset) != 0;
                    break;
                case 15 when wireType == 0:
                    item.Style = (uint)ReadVarint(span, ref offset);
                    break;
                case 16 when wireType == 0:
                    item.OriginalId = ReadVarint(span, ref offset);
                    break;
                case 18 when wireType == 2:
                    item.EquippedState.Add(ParseEquippedState(ReadLengthDelimited(span, ref offset)));
                    break;
                case 19 when wireType == 0:
                    item.Rarity = (byte)ReadVarint(span, ref offset);
                    break;
                default:
                    SkipField(span, ref offset, wireType);
                    break;
            }
        }

        return item;
    }

    private static CSOEconItemAttribute ParseEconItemAttribute(ReadOnlySpan<byte> payload)
    {
        var attr = new CSOEconItemAttribute();
        var offset = 0;

        while (offset < payload.Length)
        {
            var tag = ReadVarint(payload, ref offset);
            var field = (int)(tag >> 3);
            var wireType = (int)(tag & 0x7);

            switch (field)
            {
                case 1 when wireType == 0:
                    attr.DefIndex = (uint)ReadVarint(payload, ref offset);
                    break;
                case 2 when wireType == 0:
                    attr.Value = (uint)ReadVarint(payload, ref offset);
                    break;
                case 3 when wireType == 2:
                    attr.ValueBytes = ReadLengthDelimited(payload, ref offset).ToArray();
                    break;
                default:
                    SkipField(payload, ref offset, wireType);
                    break;
            }
        }

        return attr;
    }

    private static CSOEconItemEquipped ParseEquippedState(ReadOnlySpan<byte> payload)
    {
        var equipped = new CSOEconItemEquipped();
        var offset = 0;

        while (offset < payload.Length)
        {
            var tag = ReadVarint(payload, ref offset);
            var field = (int)(tag >> 3);
            var wireType = (int)(tag & 0x7);

            switch (field)
            {
                case 1 when wireType == 0:
                    equipped.NewClass = (uint)ReadVarint(payload, ref offset);
                    break;
                case 2 when wireType == 0:
                    equipped.NewSlot = (uint)ReadVarint(payload, ref offset);
                    break;
                default:
                    SkipField(payload, ref offset, wireType);
                    break;
            }
        }

        return equipped;
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> span, ref int offset)
    {
        ulong value = 0;
        var shift = 0;

        while (offset < span.Length)
        {
            var b = span[offset++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return value;

            shift += 7;
            if (shift >= 64)
                throw new InvalidOperationException("Invalid varint in protobuf payload.");
        }

        throw new InvalidOperationException("Unexpected end of protobuf payload while reading varint.");
    }

    private static ReadOnlySpan<byte> ReadLengthDelimited(ReadOnlySpan<byte> span, ref int offset)
    {
        var length = checked((int)ReadVarint(span, ref offset));
        if (length < 0 || offset + length > span.Length)
            throw new InvalidOperationException("Invalid length-delimited field in protobuf payload.");

        var slice = span.Slice(offset, length);
        offset += length;
        return slice;
    }

    private static void SkipField(ReadOnlySpan<byte> span, ref int offset, int wireType)
    {
        switch (wireType)
        {
            case 0:
                _ = ReadVarint(span, ref offset);
                break;
            case 1:
                offset += 8;
                break;
            case 2:
                _ = ReadLengthDelimited(span, ref offset);
                break;
            case 5:
                offset += 4;
                break;
            default:
                throw new InvalidOperationException($"Unsupported protobuf wire type: {wireType}.");
        }

        if (offset > span.Length)
            throw new InvalidOperationException("Unexpected end of protobuf payload while skipping field.");
    }

    private sealed class StickerBuilder(int slot)
    {
        public int Slot { get; } = slot;
        public int StickerId { get; set; }
        public float Wear { get; set; }
        public float Scale { get; set; }
        public float Rotation { get; set; }
        public float OffsetX { get; set; }
        public float OffsetY { get; set; }
        public int Schema { get; set; }
    }

    private sealed class KeychainBuilder
    {
        public int KeychainId { get; set; }
        public float OffsetX { get; set; }
        public float OffsetY { get; set; }
        public float OffsetZ { get; set; }
        public int Seed { get; set; }
        public int HighlightId { get; set; }
        public int StickerId { get; set; }
    }

    private static bool IsStickerTypeItem(uint defIndex) =>
        defIndex is 1209 or 1348 or 1349 or 4609;

    private static bool CanHaveStickers(uint defIndex, int paintIndex) =>
        IsStickerTypeItem(defIndex)
        || paintIndex > 0
        || defIndex is (>= 1 and <= 64) or (>= 500 and <= 526);

    [GeneratedRegex(
        """src="(?<url>https://[^"]+)"\s*title="(?:Souvenir\s+)?(?<type>Sticker|Charm|Patch):\s*(?<name>[^"]+)""",
        RegexOptions.IgnoreCase,
        matchTimeoutMilliseconds: 200)]
    private static partial Regex StickerImgRegex();

    internal static bool IsAllowedSteamCdnUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        var host = uri.Host;
        return host.Equals("steamstatic.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".steamstatic.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("steamcdn-a.akamaihd.net", StringComparison.OrdinalIgnoreCase);
    }

    private void ExtractStickerIconsFromDescriptions(JsonElement descriptions)
    {
        if (_itemDefs is null)
            return;

        var iconCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var desc in descriptions.EnumerateArray())
        {
            if (!desc.TryGetProperty("descriptions", out var innerDescs))
                continue;

            foreach (var inner in innerDescs.EnumerateArray())
            {
                if (!inner.TryGetProperty("value", out var valProp))
                    continue;

                var html = valProp.GetString();
                if (string.IsNullOrEmpty(html)
                    || !(html.Contains("sticker_info", StringComparison.OrdinalIgnoreCase)
                         || html.Contains("keychain_info", StringComparison.OrdinalIgnoreCase)))
                    continue;

                try
                {
                    foreach (Match match in StickerImgRegex().Matches(html))
                    {
                        var iconUrl = match.Groups["url"].Value;
                        var type = match.Groups["type"].Value;
                        var name = match.Groups["name"].Value.Trim();

                        if (string.IsNullOrEmpty(iconUrl)
                            || string.IsNullOrEmpty(name)
                            || !IsAllowedSteamCdnUrl(iconUrl))
                            continue;

                        var mhn = $"{type} | {name}";
                        iconCache.TryAdd(mhn, iconUrl);
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                }
            }
        }

        if (iconCache.Count > 0)
        {
            _itemDefs.PopulateIconCache(iconCache);
            _logger.LogDebug("Extracted {Count} sticker/charm icon URLs from web API descriptions", iconCache.Count);
        }
    }

    public void Dispose()
    {
        _ = DisconnectAsync();
        _casketLock.Dispose();
    }
}
