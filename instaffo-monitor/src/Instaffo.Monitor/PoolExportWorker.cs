namespace Instaffo.Monitor;

public sealed class PoolExportWorker(PoolExportStore store, PoolDescriptionSource source, Settings settings,
    ILogger<PoolExportWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (store.Active() is { } export)
                    await RunAsync(export, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                logger.LogWarning("Could not access the pool export queue ({Type})", error.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }

    private async Task RunAsync(PoolExport export, CancellationToken ct)
    {
        try
        {
            var finished = export.Processed;
            var nextRequestAt = export.NextRequestAt;
            while (store.Next(export.Id) is { } row)
            {
                var wait = nextRequestAt - DateTimeOffset.UtcNow;
                while (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : wait, ct);
                    wait = nextRequestAt - DateTimeOffset.UtcNow;
                }
                ct.ThrowIfCancellationRequested();
                var started = DateTimeOffset.UtcNow;
                var result = await source.ReadAsync(row.Vacancy.Job, ct);
                nextRequestAt = started.AddSeconds(1);
                if (result.RetryAfter is { } retry && DateTimeOffset.UtcNow.Add(retry) > nextRequestAt)
                    nextRequestAt = DateTimeOffset.UtcNow.Add(retry);
                store.Record(export.Id, row, result, nextRequestAt);
                if ((!result.RetryAfter.HasValue || row.Attempts >= 2) && ++finished % 100 == 0)
                    logger.LogInformation("Pool export {ExportId}: {Processed}/{Total} descriptions processed", export.Id, finished, export.Total);
            }

            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(settings.ExportDirectory);
            var file = Path.Combine(settings.ExportDirectory, export.FileName);
            if (!File.Exists(file))
            {
                var temp = file + ".partial";
                PoolExportWorkbook.Save(temp, store.Rows(export.Id));
                File.Move(temp, file);
            }
            store.SetStatus(export.Id, "completed");
            logger.LogInformation("Pool export {ExportId} completed with {Total} vacancies", export.Id, export.Total);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            store.SetStatus(export.Id, "failed");
            logger.LogWarning("Pool export {ExportId} failed ({Type})", export.Id, error.GetType().Name);
        }
    }
}
