namespace UserService.Messages.Bans;

/// <summary>The ban saga steps that wait for an answer from another service.</summary>
public enum BanSagaStep
{
    /// <summary>Step 2, <see cref="RemoveUserFromChannelsCommand"/>.</summary>
    Channels,

    /// <summary>Step 3, <see cref="TerminateUserStreamsCommand"/>.</summary>
    Streams
}

/// <summary>
/// Deferred by the ban saga to itself each time it sends a step command. If the step has not been
/// decided when it arrives, the attempt is treated as failed.
/// </summary>
public sealed class StepTimeout
{
    public Guid SagaId { get; init; }

    public BanSagaStep Step { get; init; }

    /// <summary>The attempt this timeout belongs to. A timeout for an old attempt is ignored.</summary>
    public int Attempt { get; init; }
}
