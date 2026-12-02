using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Rebus.Config;
using Rebus.ServiceProvider;
using Rebus.Transport.InMem;

namespace UserService.Messaging;

/// <summary>DI wiring for Rebus, used by the ban saga and the services it talks to.</summary>
public static class RebusServiceCollectionExtensions
{
    /// <summary>Value of the <c>Rebus:Transport</c> setting that selects the in-memory transport (tests only).</summary>
    public const string InMemoryTransport = "InMemory";

    internal const string BusKey = "default";

    /// <summary>
    /// Registers Rebus with the RabbitMQ transport (or the in-memory transport when
    /// <paramref name="inMemory"/> is true) and a <see cref="RebusStartService"/> that starts the
    /// bus in the background and retries until the broker is reachable.
    /// </summary>
    /// <param name="inputQueue">The queue this service reads from.</param>
    /// <param name="connectionString">EasyNetQ style connection string, for example <c>host=rabbitmq;username=guest;password=guest</c>.</param>
    /// <param name="configure">Extra configuration, for example routing and timeouts.</param>
    public static IServiceCollection AddRebusMessaging(
        this IServiceCollection services,
        string inputQueue,
        string connectionString,
        bool inMemory = false,
        Func<RebusConfigurer, RebusConfigurer>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(inputQueue);
        ArgumentNullException.ThrowIfNull(connectionString);

        var network = new InMemNetwork();
        var hostedServicesBefore = services.Count(d => d.ServiceType == typeof(IHostedService));

        services.AddRebus(
            configurer =>
            {
                configurer = inMemory
                    ? configurer.Transport(t => t.UseInMemoryTransport(network, inputQueue))
                    : configurer.Transport(t => t.UseRabbitMq(AmqpConnectionString.From(connectionString), inputQueue));

                return configure is null ? configurer : configure(configurer);
            },
            isDefaultBus: true,
            key: BusKey,
            startAutomatically: false);

        // Rebus adds its own hosted service. It creates the bus while the host starts and blocks
        // until the broker answers. Take it out of the host and run it from RebusStartService in
        // the background instead, so the host starts while the broker is down.
        var rebusHostedServices = services
            .Where(d => d.ServiceType == typeof(IHostedService))
            .Skip(hostedServicesBefore)
            .ToList();
        foreach (var descriptor in rebusHostedServices)
        {
            services.Remove(descriptor);
        }

        var createRebusInitializer = rebusHostedServices.Single().ImplementationFactory
            ?? throw new InvalidOperationException("Unexpected Rebus hosted service registration.");

        services.AddSingleton(sp => new RebusStartService(
            sp,
            (IHostedService)createRebusInitializer(sp),
            sp.GetRequiredService<IOptions<ResilienceOptions>>(),
            sp.GetRequiredService<ILogger<RebusStartService>>()));
        services.AddHostedService(sp => sp.GetRequiredService<RebusStartService>());

        return services;
    }
}
