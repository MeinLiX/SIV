using SteamKit2;

namespace SIV.Infrastructure.Steam;

public sealed class SteamConnectionService : IDisposable
{
    private readonly SteamClient _client;
    private readonly CallbackManager _callbackManager;
    private readonly SteamUser _steamUser;
    private readonly SteamFriends _steamFriends;
    private readonly SteamGameCoordinator _gameCoordinator;
    private readonly object _lifecycleLock = new();

    private CancellationTokenSource? _callbackCts;
    private Task? _callbackTask;
    private int _callbackThreadId;
    private bool _disposed;

    private volatile bool _isConnected;
    private volatile bool _isLoggedIn;
    private volatile SteamID? _steamId;
    private volatile bool _isPlayingBlocked;
    private long _blockingAppId = -1;
    private volatile string? _personaName;
    private volatile byte[]? _avatarHash;

    public SteamClient Client => _client;
    public SteamUser User => _steamUser;
    public SteamGameCoordinator GameCoordinator => _gameCoordinator;
    public CallbackManager CallbackManager => _callbackManager;

    public bool IsConnected
    {
        get => _isConnected;
        private set => _isConnected = value;
    }

    public bool IsLoggedIn
    {
        get => _isLoggedIn;
        private set => _isLoggedIn = value;
    }

    public SteamID? SteamId
    {
        get => _steamId;
        private set => _steamId = value;
    }

    public bool IsPlayingBlocked
    {
        get => _isPlayingBlocked;
        private set => _isPlayingBlocked = value;
    }

    public uint? BlockingAppId
    {
        get
        {
            var raw = Interlocked.Read(ref _blockingAppId);
            return raw >= 0 ? (uint)raw : null;
        }
        private set => Interlocked.Exchange(ref _blockingAppId, value.HasValue ? value.Value : -1L);
    }

    public string? PersonaName
    {
        get => _personaName;
        private set => _personaName = value;
    }

    public byte[]? AvatarHash
    {
        get => _avatarHash;
        private set => _avatarHash = value;
    }

    public event Action? Connected;
    public event Action<EResult>? Disconnected;
    public event Action<SteamUser.LoggedOnCallback>? LoggedOn;
    public event Action? LoggedOff;
    public event Action<SteamUser.PlayingSessionStateCallback>? PlayingSessionStateChanged;
    public event Action? PersonaStateUpdated;

    public SteamConnectionService()
    {
        _client = new SteamClient();
        _callbackManager = new CallbackManager(_client);
        _steamUser = _client.GetRequiredHandler<SteamUser>();
        _steamFriends = _client.GetRequiredHandler<SteamFriends>();
        _gameCoordinator = _client.GetRequiredHandler<SteamGameCoordinator>();

        _callbackManager.Subscribe<SteamClient.ConnectedCallback>(OnConnected);
        _callbackManager.Subscribe<SteamClient.DisconnectedCallback>(OnDisconnected);
        _callbackManager.Subscribe<SteamUser.LoggedOnCallback>(OnLoggedOn);
        _callbackManager.Subscribe<SteamUser.LoggedOffCallback>(OnLoggedOff);
        _callbackManager.Subscribe<SteamUser.PlayingSessionStateCallback>(OnPlayingSessionStateChanged);
        _callbackManager.Subscribe<SteamFriends.PersonaStateCallback>(OnPersonaState);
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            // Idempotent: do not spawn duplicate callback loops if already running.
            if (_callbackCts is { IsCancellationRequested: false } && _callbackTask is { IsCompleted: false })
            {
                if (!IsConnected)
                    _client.Connect();
                return;
            }

            _callbackCts?.Dispose();
            _callbackCts = new CancellationTokenSource();
            var token = _callbackCts.Token;
            _client.Connect();
            _callbackTask = Task.Run(() => RunCallbacks(token));
        }
    }

    public void Stop()
    {
        CancellationTokenSource? ctsToDispose;
        Task? taskToWait;
        lock (_lifecycleLock)
        {
            ctsToDispose = _callbackCts;
            taskToWait = _callbackTask;
            _callbackCts = null;
            _callbackTask = null;
        }

        try
        {
            ctsToDispose?.Cancel();
            if (taskToWait is not null
                && Environment.CurrentManagedThreadId != Volatile.Read(ref _callbackThreadId))
            {
                try
                {
                    taskToWait.Wait(TimeSpan.FromSeconds(2));
                }
                catch
                {
                }
            }
        }
        finally
        {
            ctsToDispose?.Dispose();
        }

        _client.Disconnect();

        if (IsConnected || IsLoggedIn || SteamId is not null)
        {
            ResetSessionState();
            Disconnected?.Invoke(EResult.OK);
        }
    }

    internal void RaiseDisconnectedForTest(EResult result)
    {
        ResetSessionState();
        Disconnected?.Invoke(result);
    }

    private void RunCallbacks(CancellationToken ct)
    {
        Volatile.Write(ref _callbackThreadId, Environment.CurrentManagedThreadId);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    _callbackManager.RunWaitCallbacks(TimeSpan.FromMilliseconds(100));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // Keep callback pump alive on unexpected handler exceptions.
                }
            }
        }
        finally
        {
            Volatile.Write(ref _callbackThreadId, 0);
        }
    }

    private void ResetSessionState()
    {
        IsConnected = false;
        IsLoggedIn = false;
        SteamId = null;
        IsPlayingBlocked = false;
        BlockingAppId = null;
        PersonaName = null;
        AvatarHash = null;
    }

    private void OnConnected(SteamClient.ConnectedCallback cb)
    {
        IsConnected = true;
        Connected?.Invoke();
    }

    private void OnDisconnected(SteamClient.DisconnectedCallback cb)
    {
        if (!IsConnected && !IsLoggedIn && SteamId is null) return;

        ResetSessionState();
        Disconnected?.Invoke(EResult.NoConnection);
    }

    private void OnLoggedOn(SteamUser.LoggedOnCallback cb)
    {
        if (cb.Result == EResult.OK)
        {
            IsLoggedIn = true;
            SteamId = cb.ClientSteamID;
            if (cb.ClientSteamID is not null)
                _steamFriends.RequestFriendInfo(cb.ClientSteamID, EClientPersonaStateFlag.PlayerName | EClientPersonaStateFlag.Presence);
        }
        LoggedOn?.Invoke(cb);
    }

    private void OnLoggedOff(SteamUser.LoggedOffCallback cb)
    {
        IsLoggedIn = false;
        LoggedOff?.Invoke();
    }

    private void OnPlayingSessionStateChanged(SteamUser.PlayingSessionStateCallback cb)
    {
        IsPlayingBlocked = cb.PlayingBlocked;
        BlockingAppId = cb.PlayingBlocked ? cb.PlayingAppID : null;
        PlayingSessionStateChanged?.Invoke(cb);
    }

    private void OnPersonaState(SteamFriends.PersonaStateCallback cb)
    {
        if (cb.FriendID == SteamId)
        {
            PersonaName = cb.Name;
            AvatarHash = cb.AvatarHash;
            PersonaStateUpdated?.Invoke();
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            cts = _callbackCts;
            task = _callbackTask;
            _callbackCts = null;
            _callbackTask = null;
        }

        cts?.Cancel();
        if (task is not null
            && Environment.CurrentManagedThreadId != Volatile.Read(ref _callbackThreadId))
        {
            try
            {
                task.Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
            }
        }
        cts?.Dispose();
        _client.Disconnect();
    }
}
