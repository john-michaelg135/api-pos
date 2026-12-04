using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Applications.Probe.Anomaly;

/// <summary>
/// The only process that scans for anomalies (issue #49). Every PROBE_ANOMALY_SCAN_MINUTES (default 10) it runs a
/// history replay when one is due, then the incremental scan, in its own scope. A failed tick saves nothing past
/// the last good save, so the watermark stays put and the next tick retries the same records. Ticks never overlap.
/// The Probe page and the alert API only read stored alerts.
/// </summary>
public sealed class ProbeAnomalyScanBackgroundService : BackgroundService
{
    private readonly IServiceProvider _services;
    private readonly ProbeAnomalyOptions _options;
    private readonly ILogger<ProbeAnomalyScanBackgroundService> _logger;

    public ProbeAnomalyScanBackgroundService(IServiceProvider services, ProbeAnomalyOptions options, ILogger<ProbeAnomalyScanBackgroundService> logger)
    {
        _services = services;
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_options.ScanMinutes <= 0)
        {
            _logger.LogInformation("Probe anomaly scan is turned off (PROBE_ANOMALY_SCAN_MINUTES=0).");
            return;
        }

        try
        {
            await Task.Delay(_options.StartDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(_options.ScanMinutes));
        do
        {
            try
            {
                using var scope = _services.CreateScope();
                var scanner = scope.ServiceProvider.GetRequiredService<ProbeAnomalyScanner>();
                await scanner.RunAsync(DateTime.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Logged by the scanner; keep the scheduler alive for the retry.
                _logger.LogDebug(ex, "Probe anomaly scan tick failed.");
            }
        }
        while (await NextTickAsync(timer, stoppingToken));
    }

    private static async Task<bool> NextTickAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
