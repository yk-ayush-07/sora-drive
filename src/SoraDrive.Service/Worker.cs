using SoraDrive.SyncEngine;

namespace SoraDrive.Service;

public sealed class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;
    private readonly SoraSyncOrchestrator _orchestrator;

    public Worker(ILogger<Worker> logger, SoraSyncOrchestrator orchestrator)
    {
        _logger = logger;
        _orchestrator = orchestrator;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Mutex.TryOpenExisting(@"Local\SoraDrive_UnifiedTrayApp_Mutex", out var desktopMutex))
        {
            desktopMutex.Dispose();
            _logger.LogInformation("Sora Drive desktop tray app is active; Windows service standing by to avoid duplicate mounts.");
            try
            {
                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Sora Drive Sync Service stopping...");
            }
            return;
        }

        _logger.LogInformation("Sora Drive Sync Service starting...");
        await _orchestrator.InitializeAsync(stoppingToken);
        await _orchestrator.StartAllMountsAsync(stoppingToken);

        _logger.LogInformation("Sora Drive Sync Root active at {Path}", _orchestrator.CurrentConfig.SyncRootPath);

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Sora Drive Sync Service stopping...");
        }
        finally
        {
            _orchestrator.Dispose();
        }
    }
}
