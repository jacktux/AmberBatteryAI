using AmberBatteryAI.Models;

namespace AmberBatteryAI.Services;

public class BatteryOptimizerWorker(
    OptimizationCycle cycle,
    IDecisionSink sink,
    OptimizerState state,
    IConfiguration config,
    ILogger<BatteryOptimizerWorker> logger,
    TimeProvider clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int intervalMinutes = config.GetValue("Optimizer:IntervalMinutes", 30);

        while (!stoppingToken.IsCancellationRequested)
        {
            state.SetRunning(true);
            try
            {
                logger.LogInformation("Starting AI battery optimization cycle...");
                var (trigger, triggerReason) = state.ConsumeTrigger();
                await cycle.RunAsync(trigger, triggerReason, stoppingToken);
            }
            catch (Exception ex)
            {
                var cause = ex is CycleFailedException { InnerException: { } inner } ? inner : ex;
                logger.LogError(cause, "Error during optimization cycle.");
                state.RecordError(cause.Message);

                if (!stoppingToken.IsCancellationRequested)
                {
                    var failed = (ex is CycleFailedException cf ? cf.Partial : new DecisionLogEntry { Timestamp = clock.GetLocalNow() }) with
                    {
                        Outcome = DecisionOutcome.Error,
                        Note = cause.Message
                    };
                    await sink.RecordAsync(failed, stoppingToken);
                }
            }
            finally
            {
                state.SetRunning(false);
            }

            var nextRun = clock.GetUtcNow().AddMinutes(intervalMinutes);
            state.SetNextRun(nextRun);

            try
            {
                var delayToken = state.GetDelayToken(stoppingToken);
                await Task.Delay(TimeSpan.FromMinutes(intervalMinutes), delayToken);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogInformation("Immediate optimization run triggered from dashboard.");
            }
        }
    }
}
