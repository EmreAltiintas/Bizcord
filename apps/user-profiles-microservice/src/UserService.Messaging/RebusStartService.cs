using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Retry;
using Rebus.Config;
using Rebus.ServiceProvider;

namespace UserService.Messaging;

/// <summary>
/// Starts the Rebus bus in the background after the host has started. Starting needs the broker,
/// so it is retried with backoff until it works. This keeps the host up while the broker is down,
/// as the subscription service does for EasyNetQ.
/// </summary>
public sealed class RebusStartService : BackgroundService
{
    private readonly IServiceProvider _services;
    private readonly IHostedService _rebusInitializer;
    private readonly ResiliencePipeline _pipeline;

    public RebusStartService(
        IServiceProvider services,
        IHostedService rebusInitializer,
        IOptions<ResilienceOptions> options,
        ILogger<RebusStartService> logger)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _services = services;
        _rebusInitializer = rebusInitializer;
        var subscribe = options.Value.Subscribe;

        _pipeline = new ResiliencePipelineBuilder()
            .AddRetry(new RetryStrategyOptions
            {
                ShouldHandle = new PredicateBuilder().Handle<Exception>(),
                MaxRetryAttempts = int.MaxValue,
                Delay = subscribe.InitialDelay,
                MaxDelay = subscribe.MaxDelay,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                OnRetry = args =>
                {
                    logger.LogWarning(
                        args.Outcome.Exception,
                        "Starting Rebus failed (attempt {Attempt}), retrying in {Delay}",
                        args.AttemptNumber + 1, args.RetryDelay);
                    return default;
                }
            })
            .Build();
    }

    public bool IsStarted { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _pipeline.ExecuteAsync(
            async ct =>
            {
                // Rebus' own hosted service creates the bus and waits for the broker. It runs off
                // the host's startup path, on a worker thread.
                await Task.Run(() => _rebusInitializer.StartAsync(ct), ct);
                _services.GetRequiredService<IBusRegistry>().StartBus(RebusServiceCollectionExtensions.BusKey);
            },
            stoppingToken);

        IsStarted = true;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await _rebusInitializer.StopAsync(cancellationToken);
    }
}
