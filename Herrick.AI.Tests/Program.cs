using Herrick.AI.Tests;

// Tests change environment variables, so they run one at a time.
[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]

// The tests run copies of this program in place of each CLI.
if (Environment.GetEnvironmentVariable(FakeCli.Fixture) == FakeCli.On)
    return await FakeCli.RunAsync(args);

// Otherwise run the tests, as xUnit's own entry point does.
if (args.Any(arg => arg is "--server" or "--internal-msbuild-node"))
    return await Xunit.MicrosoftTestingPlatform.TestPlatformTestFramework.RunAsync(args,
        SelfRegisteredExtensions.AddSelfRegisteredExtensions);
return await Xunit.Runner.InProc.SystemConsole.ConsoleRunner.Run(args);
