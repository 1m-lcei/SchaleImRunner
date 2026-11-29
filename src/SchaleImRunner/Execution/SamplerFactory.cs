using Microsoft.Extensions.Logging;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using ZLogger;

namespace SchaleImRunner.Execution;

public sealed class SamplerFactory(ILogger<SamplerFactory> logger, TimeProvider timeProvider)
{
    public CompiledSampler Create(
        Preset preset,
        ulong available = Cells.All,
        int? maxStates = null,
        int? maxEdges = null,
        long? maxBytes = null,
        CancellationToken cancellationToken = default
    )
    {
        long started = timeProvider.GetTimestamp();
        try
        {
            var sampler = new CompiledSampler(
                preset,
                available,
                maxStates,
                maxEdges,
                maxBytes,
                cancellationToken
            );
            double elapsedMilliseconds = timeProvider.GetElapsedTime(started).TotalMilliseconds;
            logger.ZLogInformation(
                $"Sampler compiled: nodes={sampler.NodeCount}, edges={sampler.EdgeCount}, elapsedMilliseconds={elapsedMilliseconds}"
            );
            return sampler;
        }
        catch (OperationCanceledException)
        {
            logger.ZLogInformation($"Sampler compilation cancelled.");
            throw;
        }
        catch (SamplerLimitException exception)
        {
            logger.ZLogWarning(exception, $"Sampler compilation reached its resource limit.");
            throw;
        }
        catch (Exception exception)
        {
            logger.ZLogError(exception, $"Sampler compilation failed.");
            throw;
        }
    }
}
