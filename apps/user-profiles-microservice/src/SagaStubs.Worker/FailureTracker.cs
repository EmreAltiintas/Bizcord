using System.Collections.Concurrent;

namespace SagaStubs.Worker;

/// <summary>Counts attempts per saga id and operation, and decides which ones should fail.</summary>
public sealed class FailureTracker
{
    private readonly int _failFirstAttempts;
    private readonly int _dropReplyFirstAttempts;
    private readonly ConcurrentDictionary<(Guid SagaId, string Operation), int> _attempts = new();
    private readonly ConcurrentDictionary<(Guid SagaId, string Operation), int> _replyAttempts = new();

    public FailureTracker(int failFirstAttempts, int dropReplyFirstAttempts = 0)
    {
        _failFirstAttempts = failFirstAttempts;
        _dropReplyFirstAttempts = dropReplyFirstAttempts;
    }

    /// <summary>Registers an attempt of <paramref name="operation"/> for <paramref name="sagaId"/> and returns true if it should fail.</summary>
    public bool ShouldFail(Guid sagaId, string operation) =>
        _attempts.AddOrUpdate((sagaId, operation), 1, (_, count) => count + 1) <= _failFirstAttempts;

    /// <summary>Registers an attempt of <paramref name="operation"/> for <paramref name="sagaId"/> and returns true if the reply should be dropped.</summary>
    public bool ShouldDropReply(Guid sagaId, string operation) =>
        _replyAttempts.AddOrUpdate((sagaId, operation), 1, (_, count) => count + 1) <= _dropReplyFirstAttempts;
}
