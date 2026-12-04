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
    }
}
