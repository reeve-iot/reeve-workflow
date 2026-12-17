using System.Diagnostics;
using AwesomeAssertions;
using static ReeveWorkflow.Machine.Tests.Support.MachineFixtures;

namespace ReeveWorkflow.Machine.Tests;

public class MachineDeterminismTests
{
    [Fact]
    public async Task Fresh_processes_lower_the_same_canvas_to_the_fingerprint_this_process_gets()
    {
        var here = FixedProgram().Fingerprint;

        var first = await FingerprintInFreshProcessAsync(string.Empty);
        var second = await FingerprintInFreshProcessAsync("pl-PL");

        first.Should().Be(here);
        second.Should().Be(here);
        second.Should().Be(first);
    }

    private static async Task<string> FingerprintInFreshProcessAsync(string culture)
    {
        var probe = Path.Combine(AppContext.BaseDirectory, "ReeveWorkflow.Machine.Probe.dll");
        var start = new ProcessStartInfo(DotnetHost(), $"\"{probe}\" \"{culture}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "0";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The probe did not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        process.ExitCode.Should().Be(0, await errors);
        return (await output).Trim();
    }

    private static string DotnetHost()
    {
        var current = Environment.ProcessPath;
        if (current is not null && string.Equals(Path.GetFileNameWithoutExtension(current), "dotnet", StringComparison.Ordinal))
            return current;
        return Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
    }
}
