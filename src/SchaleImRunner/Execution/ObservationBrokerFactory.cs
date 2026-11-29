using Microsoft.Extensions.Logging;
using SchaleImRunner.Inference;

namespace SchaleImRunner.Execution;

public sealed class ObservationBrokerFactory(
    IObservationKernel kernel,
    ILogger<ObservationBroker> logger,
    TimeProvider timeProvider
)
{
    // The caller owns the worker lifetime and awaits DisposeAsync before disposing DI services.
    public ObservationBroker Create(
        ObservationBrokerOptions? options = null,
        RunResources? resources = null
    ) => new(kernel, logger, timeProvider, options, resources);
}
