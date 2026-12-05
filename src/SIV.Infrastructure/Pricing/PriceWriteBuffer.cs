using Microsoft.Extensions.Logging;
using SIV.Application.Interfaces;
using SIV.Domain.Entities;
using System.Threading.Channels;

namespace SIV.Infrastructure.Pricing;

/// <summary>
/// Buffered SQLite write-behind channel for resolved prices with batched persistence,
/// explicit flush/discard support, and guaranteed drain-on-dispose.
/// </summary>
internal sealed class PriceWriteBuffer : IDisposable
{
    private static readonly TimeSpan WriteFlushInterval = TimeSpan.FromMilliseconds(500);
    private const int WriteBatchMaxSize = 20;

    private readonly IPriceRepository _repo;
    private readonly ILogger _logger;
    private readonly Channel<Price> _writeChannel = Channel.CreateUnbounded<Price>(
        new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _flusherTask;
    private int _disposed;

    public PriceWriteBuffer(IPriceRepository repo, ILogger logger)
    {
        _repo = repo ?? throw new ArgumentNullException(nameof(repo));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _flusherTask = Task.Run(RunFlusherAsync);
    }

    public void Enqueue(string name, decimal priceUsd, string source, uint appId, DateTime updatedAtUtc, bool isUnavailable)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(name))
            return;

        var encoded = Uri.EscapeDataString(name);
        var url = string.Equals(source, CsgoTraderPriceFeed.SourceName, StringComparison.OrdinalIgnoreCase)
            ? CsgoTraderPriceFeed.FeedUrl
            : $"https://steamcommunity.com/market/priceoverview/?appid={appId}&currency=1&country=US&market_hash_name={encoded}";

        _writeChannel.Writer.TryWrite(new Price
        {
            MarketHashName = name,
            PriceUSD = priceUsd,
            Source = source,
            RequestUrl = url,
            UpdatedAt = updatedAtUtc,
            IsUnavailable = isUnavailable
        });
    }

    public async Task FlushAsync(CancellationToken ct = default)
    {
        var batch = new List<Price>();
        while (_writeChannel.Reader.TryRead(out var item))
            batch.Add(item);

        if (batch.Count > 0)
            await _repo.UpsertPricesAsync(batch, ct).ConfigureAwait(false);
    }

    public void DiscardPending()
    {
        while (_writeChannel.Reader.TryRead(out _))
        {
        }
    }

    private async Task RunFlusherAsync()
    {
        var ct = _disposeCts.Token;
        var batch = new List<Price>(WriteBatchMaxSize);

        try
        {
            while (await _writeChannel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                batch.Clear();
                while (batch.Count < WriteBatchMaxSize && _writeChannel.Reader.TryRead(out var item))
                    batch.Add(item);

                if (batch.Count < WriteBatchMaxSize)
                {
                    try
                    {
                        await Task.Delay(WriteFlushInterval, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }

                    while (batch.Count < WriteBatchMaxSize && _writeChannel.Reader.TryRead(out var more))
                        batch.Add(more);
                }

                if (batch.Count > 0)
                {
                    try
                    {
                        await _repo.UpsertPricesAsync(batch, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to flush {Count} buffered price writes to SQLite", batch.Count);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            // Guaranteed drain regardless of whether exit came via channel completion or cancellation.
            batch.Clear();
            while (_writeChannel.Reader.TryRead(out var leftover))
                batch.Add(leftover);

            if (batch.Count > 0)
            {
                try
                {
                    await _repo.UpsertPricesAsync(batch, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort flush during shutdown.
                }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _writeChannel.Writer.TryComplete();
        _disposeCts.Cancel();

        try
        {
            _flusherTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore shutdown wait errors.
        }

        _disposeCts.Dispose();
    }
}
