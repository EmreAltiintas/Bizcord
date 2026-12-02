using Rebus.Sagas;

namespace UserService.Application.Sagas.Ban;

/// <summary>
/// Data stored by Rebus for one running ban saga. Messages are correlated on <see cref="SagaId"/>.
/// </summary>
public sealed class BanSagaData : SagaData
{
    public Guid SagaId { get; set; }

    public BanSagaState State { get; set; } = new();
}
