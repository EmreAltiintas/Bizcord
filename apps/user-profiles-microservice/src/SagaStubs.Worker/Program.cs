using Rebus.Config;
using Rebus.ServiceProvider;
using SagaStubs.Worker;
using UserService.Messages.Bans;
using UserService.Messaging;

var builder = Host.CreateApplicationBuilder(args);

var stub = builder.Configuration.GetSection(StubOptions.SectionName).Get<StubOptions>() ?? new StubOptions();

builder.Services.Configure<ResilienceOptions>(
    builder.Configuration.GetSection(ResilienceOptions.SectionName));

builder.Services.AddSingleton(new FailureTracker(stub.FailFirstAttempts, stub.DropReplyFirstAttempts));

var connectionString = builder.Configuration.GetConnectionString("RabbitMq") ?? "host=localhost";

switch (stub.Role.ToLowerInvariant())
{
    case StubOptions.ChannelRole:
        builder.Services.AddRebusMessaging(SagaQueues.ChannelService, connectionString);
        builder.Services.AddRebusHandler<ChannelStubHandler>();
        break;
    case StubOptions.StreamingRole:
        builder.Services.AddRebusMessaging(SagaQueues.StreamingService, connectionString);
        builder.Services.AddRebusHandler<StreamingStubHandler>();
        break;
    default:
        throw new InvalidOperationException(
            $"{StubOptions.SectionName}:Role must be '{StubOptions.ChannelRole}' or '{StubOptions.StreamingRole}', but was '{stub.Role}'.");
}

builder.Build().Run();
