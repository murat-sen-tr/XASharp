namespace XASharp.Samples.HttpOrderServices;

internal sealed class RecoveryWorker(TransactionCoordinator owner, ILogger<RecoveryWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        owner.RunRecoveryAsync(TimeSpan.FromSeconds(2), result =>
        {
            if (!result.Status.Complete) logger.LogWarning("Recovery pending for {Transaction}: {Errors}",
                result.Status.Id, string.Join(", ", result.Errors));
        }, stoppingToken);
}
