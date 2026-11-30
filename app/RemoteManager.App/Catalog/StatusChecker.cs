using System.Diagnostics;
using System.Net.Sockets;
using Avalonia.Threading;

namespace RemoteManager.Catalog;

/// <summary>
/// Server status (docs/ui-spec.md §2.0.5): a TCP connection to host:port, 3 s timeout, at most 4 checks at a time,
/// one per address even when several servers share it, again every 2 minutes. No ICMP. Servers reached through
/// ProxyJump or an SSH tunnel are not checked (a direct check would say nothing about them).
/// </summary>
internal sealed class StatusChecker : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3), Period = TimeSpan.FromMinutes(2);
    private readonly ServerCatalog catalog;
    private readonly SemaphoreSlim gate = new(4);
    private readonly DispatcherTimer timer;
    private int round;

    /// <summary>On the UI thread after a round finished.</summary>
    public event Action Updated;
    public DateTime LastRound { get; private set; }

    public StatusChecker(ServerCatalog catalog)
    {
        this.catalog = catalog;
        timer = new DispatcherTimer(Period, DispatcherPriority.Background, (_, _) => CheckNow());
        timer.Start();
    }

    public void CheckNow() => _ = Round(Interlocked.Increment(ref round));

    private async Task Round(int number)
    {
        var groups = catalog.Servers.Where(item => item.Probe && !string.IsNullOrEmpty(item.Host) && item.Port > 0)
            .GroupBy(item => (Host: item.Host.ToLowerInvariant(), item.Port)).ToList();
        await Task.WhenAll(groups.Select(async group =>
        {
            var (state, latency) = await Probe(group.Key.Host, group.Key.Port);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                foreach (var item in group)
                {
                    item.State = state;
                    item.LatencyMs = latency;
                    item.RaiseChanged();
                }
            });
        }));
        if (number != round) return; // a newer round started meanwhile
        await Dispatcher.UIThread.InvokeAsync(() => { LastRound = DateTime.Now; Updated?.Invoke(); });
    }

    private async Task<(ServerState, int)> Probe(string host, int port)
    {
        await gate.WaitAsync();
        try
        {
            using var client = new TcpClient();
            using var cancel = new CancellationTokenSource(Timeout);
            var watch = Stopwatch.StartNew();
            await client.ConnectAsync(host, port, cancel.Token);
            return (ServerState.Online, Math.Max(1, (int)watch.ElapsedMilliseconds));
        }
        catch (Exception error) when (error is SocketException or OperationCanceledException or ArgumentException)
        {
            return (ServerState.Offline, 0);
        }
        finally { gate.Release(); }
    }

    public void Dispose() => timer.Stop();
}
