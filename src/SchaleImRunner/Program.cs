using System.Text;
using ConsoleAppFramework;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SchaleImRunner;
using SchaleImRunner.Execution;
using ZLogger;

Console.OutputEncoding = new UTF8Encoding(false);
await using var services = new ServiceCollection().AddRunnerServices().BuildServiceProvider();
var logger = services.GetRequiredService<ILogger<Program>>();
ConsoleApp.ServiceProvider = services;
ConsoleApp.Log = message => logger.ZLogInformation($"{message}");
ConsoleApp.LogError = message => logger.ZLogError($"{message}");
var app = ConsoleApp.Create();
app.Add<RunnerCommands>();
try
{
    await app.RunAsync(args.Length == 0 ? ["--help"] : args, disposeServiceProvider: false);
}
catch (Exception error)
{
    logger.ZLogError(error, $"CLI failed.");
    Environment.ExitCode = 1;
}
