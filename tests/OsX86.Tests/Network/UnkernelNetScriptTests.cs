using System.Diagnostics;
using OsX86.Tests.Images;
using Xunit.Abstractions;

namespace OsX86.Tests.Network;

/// <summary>
/// The JavaScript network backend of an unkernel guest (<c>wwwroot/engine/unkernel-net.js</c>, ADR
/// 0004 of Os-x86), tested by Node with <c>unkernel-net-tests.mjs</c>: lookups, a connection with its
/// bytes, ends and drain, a refusal, destroy, pause and resume, UDP refused, close. Node 22 or later
/// is needed (it loads the ES module); without it the test is skipped locally and fails in the CI.
/// </summary>
[Trait("Category", "unit")]
public sealed class UnkernelNetScriptTests(ITestOutputHelper output)
{
    [SkippableFact]
    public void The_unkernel_network_backend_passes_its_node_tests()
    {
        string node = RequireNode();
        string script = Path.Combine(PythonTools.RepositoryRoot, "tests", "OsX86.Tests", "Network", "unkernel-net-tests.mjs");
        var start = new ProcessStartInfo(node)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = PythonTools.RepositoryRoot,
        };
        start.ArgumentList.Add(script);
        start.ArgumentList.Add(PythonTools.RepositoryRoot);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("node did not start");
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        string stdout = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(60_000), "the node tests did not finish within a minute");
        output.WriteLine(stdout);
        output.WriteLine(stderr.Result);

        Assert.True(process.ExitCode == 0, $"node unkernel-net-tests.mjs exited with {process.ExitCode}:\n{stdout}\n{stderr.Result}");
        Assert.Contains("ok a connection carries its bytes both ways, its ends and its drain", stdout, StringComparison.Ordinal);
        Assert.Contains(" 0 failed", stdout, StringComparison.Ordinal);
    }

    private static string RequireNode()
    {
        foreach (string candidate in new[] { Environment.GetEnvironmentVariable("OSX86_NODE"), "node" }.OfType<string>().Where(c => c.Length > 0))
        {
            try
            {
                var start = new ProcessStartInfo(candidate)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                start.ArgumentList.Add("-e");
                start.ArgumentList.Add("process.stdout.write(String(Number(process.versions.node.split('.')[0]) >= 22))");
                using Process? process = Process.Start(start);
                if (process is null)
                {
                    continue;
                }

                string text = process.StandardOutput.ReadToEnd();
                process.StandardError.ReadToEnd();
                process.WaitForExit(30_000);
                if (process.ExitCode == 0 && text == "true")
                {
                    return candidate;
                }
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // not installed under that name
            }
        }

        const string message = "No Node 22 or later found: the network backend script cannot be tested.";
        Skip.If(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")), message);
        throw new InvalidOperationException(message);
    }
}
