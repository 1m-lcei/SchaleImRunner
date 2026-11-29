using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using SchaleImRunner.Inference;
using SchaleImRunner.Policies;
using SchaleImRunner.Storage;
using ZLogger;

namespace SchaleImRunner.Execution;

public static class RunnerServices
{
    public static IServiceCollection AddRunnerServices(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddLogging(logging =>
            logging
                .AddFilter(
                    (category, level) =>
                        level >= LogLevel.Warning
                        || level == LogLevel.Information
                            && (
                                category == typeof(RunCoordinator).FullName
                                || category == typeof(RunnerCommands).FullName
                                || category is "Program" or "Acceptance"
                            )
                )
                .AddZLoggerConsole(
                    (options, provider) =>
                    {
                        options.TimeProvider = provider.GetRequiredService<TimeProvider>();
                        options.UseJsonFormatter();
                        options.LogToStandardErrorThreshold = LogLevel.Warning;
                    }
                )
        );
        services.AddSingleton<SamplerFactory>();
        services.AddSingleton<BoardStoreFactory>();
        services.AddSingleton<EventJournalFactory>();
        services.AddSingleton<RunCoordinator>();
        services.TryAddSingleton<IObservationKernel, ObservationKernel>();
        services.AddSingleton<ObservationBrokerFactory>();
        services.AddSingleton<PolicyEvaluatorFactory>();
        services.AddSingleton<OpeningBookGenerator>();
        return services;
    }
}
