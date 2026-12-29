using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

sealed record Snapshot(List<Game> Games, double Rate, int Libraries, double[] Samples, string Warning, DateTime Time);

sealed class MonitorSession(Settings settings, Action<Snapshot?> scanned, Action<string, string> status)
{
    readonly CancellationTokenSource stop = new();
    Task scan = Task.CompletedTask, network = Task.CompletedTask;
    public void Start()
    {
        var token = stop.Token;
        Broker? broker = settings.host == "" ? null : new Broker(settings, status);
        if (broker != null) network = Task.Run(() => broker.RunAsync(token));
        scan = Task.Run(async () =>
        {
            var steam = new Steam();
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
            do
            {
                Snapshot? data = null;
                try
                {
                    var games = steam.Scan(settings.root);
                    data = new Snapshot(games, steam.rate, steam.libraries, steam.samples, steam.Warning, DateTime.Now);
                }
                catch (Exception e) when (Steam.ReadError(e))
                {
                    Diagnostics.Log.Record("Steam scan", e);
                    // A missing library is distinct from an empty queue.
                }
                token.ThrowIfCancellationRequested();
                broker?.Update(data);
                scanned(data);
            } while (await timer.WaitForNextTickAsync(token));
        });
    }
    public async Task StopAsync()
    {
        await stop.CancelAsync();
        try { await Task.WhenAll(scan, network).WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (TimeoutException)
        {
            // A sleeping disk can outlast shutdown. The cancelled scan cannot publish.
        }
        finally { stop.Dispose(); }
    }
}

