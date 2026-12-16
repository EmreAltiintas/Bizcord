using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.IdentityModel.Tokens;
using UserService.Api;
using UserService.Api.GraphQL;
using UserService.Api.Vault;
using Rebus.Config;
using Rebus.Persistence.InMem;
using Rebus.Retry.Simple;
using Rebus.Routing.TypeBased;
using Rebus.ServiceProvider;
using UserService.Application;
using UserService.Application.Sagas.Ban;
using UserService.Messages.Bans;
using UserService.Messaging;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

builder.Configuration.AddVaultSecrets();

var signingKey = builder.Configuration["Jwt:SigningKey"]
    ?? throw new InvalidOperationException("Jwt:SigningKey is required.");

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey)),
            NameClaimType = "sub",
            RoleClaimType = "role",
            ClockSkew = TimeSpan.Zero
        };
    });
builder.Services.AddAuthorization(AuthorizationPolicies.Register);

builder.Services.AddControllers();
builder.Services.AddGraphQLPresentation();
builder.Services.AddApplication();
// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// Messaging: registers IMessageClient (EasyNetQ-backed) behind our broker-agnostic
// abstraction. Points at the local docker-compose RabbitMQ by default; override via the
// "RabbitMq" connection string (appsettings.json / environment variables).
builder.Services.AddMessageClient(options =>
    options.ConnectionString =
        builder.Configuration.GetConnectionString("RabbitMq") ?? "host=localhost");

builder.Services.Configure<ResilienceOptions>(
    builder.Configuration.GetSection(ResilienceOptions.SectionName));

builder.Services.AddSingleton<MessageSubscriptionService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<MessageSubscriptionService>());

// The ban saga runs on Rebus. Commands are routed to the stand-in Channel and Streaming services
// by queue name. Saga data and deferred messages (retry backoff) are kept in memory.
builder.Services.AddRebusMessaging(
    SagaQueues.UserService,
    builder.Configuration.GetConnectionString("RabbitMq") ?? "host=localhost",
    inMemory: builder.Configuration["Rebus:Transport"] == RebusServiceCollectionExtensions.InMemoryTransport,
    configure: rebus => rebus
        .Routing(r => r.TypeBased()
            .Map<RemoveUserFromChannelsCommand>(SagaQueues.ChannelService)
            .Map<RestoreChannelMembershipCommand>(SagaQueues.ChannelService)
            .Map<TerminateUserStreamsCommand>(SagaQueues.StreamingService))
        .Sagas(s => s.StoreInMemory())
        .Timeouts(t => t.StoreInMemory())
        .Options(o => o.RetryStrategy(maxDeliveryAttempts: 3)));
builder.Services.AddSingleton(
    builder.Configuration.GetSection(BanSagaOptions.SectionName).Get<BanSagaOptions>() ?? new BanSagaOptions());
builder.Services.AddRebusHandler<BanSaga>();
builder.Services.AddRebusHandler<UnbanUserHandler>();
builder.Services.AddRebusHandler<RestoreResultHandler>();

builder.Services.AddHealthChecks()
    .AddCheck<MessagingHealthCheck>("messaging", tags: new[] { "ready" });

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapGraphQL();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });

app.Run();


public partial class Program;

