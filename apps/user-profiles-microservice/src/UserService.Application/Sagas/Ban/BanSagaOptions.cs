namespace UserService.Application.Sagas.Ban;

/// <summary>Settings for <see cref="BanSaga"/>, bound from the "BanSaga" configuration section.</summary>
public sealed class BanSagaOptions
{
    public const string SectionName = "BanSaga";

    /// <summary>How long a step waits for an answer before the attempt counts as failed.</summary>
    public TimeSpan StepTimeout { get; set; } = TimeSpan.FromSeconds(5);
}
