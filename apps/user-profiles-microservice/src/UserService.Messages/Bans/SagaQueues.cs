namespace UserService.Messages.Bans;

/// <summary>Rebus input queue names of the services that take part in the ban saga.</summary>
public static class SagaQueues
{
    public const string UserService = "user-service";

    public const string ChannelService = "channel-stub";

    public const string StreamingService = "streaming-stub";
}
