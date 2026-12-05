namespace SIV.UI.Services;

public sealed class UiThreadDispatcher
{
    private readonly SynchronizationContext? _context;

    public static UiThreadDispatcher Immediate { get; } = new(null);

    public UiThreadDispatcher()
        : this(SynchronizationContext.Current)
    {
    }

    public UiThreadDispatcher(SynchronizationContext? context)
    {
        _context = context;
    }

    public bool HasContext => _context is not null;

    public bool IsOnUiThread => _context is null || _context == SynchronizationContext.Current;

    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (_context is not null && _context != SynchronizationContext.Current)
            _context.Post(static state => ((Action)state!)(), action);
        else
            action();
    }
}
