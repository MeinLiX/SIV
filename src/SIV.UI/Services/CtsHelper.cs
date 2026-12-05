namespace SIV.UI.Services;

public static class CtsHelper
{
    public static void CancelAndDispose(ref CancellationTokenSource? ctsField)
    {
        var cts = Interlocked.Exchange(ref ctsField, null);
        if (cts is null)
            return;

        CancelAndDisposeSafe(cts);
    }

    public static CancellationTokenSource Replace(ref CancellationTokenSource? ctsField, params CancellationToken[] linkedTokens)
    {
        var next = linkedTokens.Length > 0
            ? CancellationTokenSource.CreateLinkedTokenSource(linkedTokens)
            : new CancellationTokenSource();

        var previous = Interlocked.Exchange(ref ctsField, next);
        if (previous is not null)
            CancelAndDisposeSafe(previous);

        return next;
    }

    public static void TryDisposeIfCurrent(ref CancellationTokenSource? ctsField, CancellationTokenSource expected)
    {
        var previous = Interlocked.CompareExchange(ref ctsField, null, expected);
        if (ReferenceEquals(previous, expected))
            DisposeSafe(expected);
    }

    public static void CancelSafe(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;

        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public static void DisposeSafe(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;

        try { cts.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    private static void CancelAndDisposeSafe(CancellationTokenSource cts)
    {
        CancelSafe(cts);
        DisposeSafe(cts);
    }
}
