using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Cuda;

public interface IObservationBackend : IAsyncDisposable
{
    Task<ObservationBundle?> TryEvaluateAsync(
        PublicState state,
        CancellationToken cancellationToken = default
    );
}
