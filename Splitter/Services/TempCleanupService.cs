using Splitter.Services;

namespace YmlSplitter.Services;

public class TempCleanupService : BackgroundService
{
    private readonly TempStorage _storage;
    private readonly ILogger<TempCleanupService> _log;

    public TempCleanupService(TempStorage storage, ILogger<TempCleanupService> log)
    {
        _storage = storage;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                _storage.Cleanup(TimeSpan.FromMinutes(30));
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Temp cleanup failed");
            }

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}