using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Playwright;
using OsX86.Engine;
using OsX86.Feature;
using OsX86.Interface;
using OsX86.Network;
using OsX86.Profiles;
using OsX86.Storage;
using OsX86.Tests.Guest;
using OsX86.Vm;
using Xunit.Abstractions;

namespace OsX86.Tests.Vm;

/// <summary>
/// The <c>guest</c> test of Kazo Droid work item 2 (ADR 0001, ADR 0005): the unkernel engine. In a
/// real browser, with the production <see cref="Engine.Unkernel.UnkernelEngine"/>, image store and VM
/// manager (only the JS interop is replaced by Playwright), the <c>x86</c> command does what a user does:
/// <list type="number">
/// <item><c>x86 vm create --profile alpine-aarch64</c>;</item>
/// <item><c>x86 shell</c> downloads the pack from a local origin into the OPFS, boots Linux compiled
/// to WebAssembly on the Alpine aarch64 distribution read in place from the payload, and opens a
/// terminal session (pty) of the engine, not the serial console: a command answers from an aarch64
/// guest, Ctrl+C interrupts a program, <c>exit</c> gives its code back;</item>
/// <item>the shell was the last application: the VM stops after the grace.</item>
/// </list>
/// Skipped when the pack is not built (<c>python -I images/alpine-aarch64/build-alpine-aarch64.py</c>),
/// when unkernel is not vendored in <c>wwwroot/unkernel</c> (or <c>OSX86_UNKERNEL_DIR</c> names
/// another directory with <c>web.mjs</c> and <c>default.wasm</c>), or when no browser can be launched.
/// </summary>
[Trait("Category", "guest")]
[Collection(X86CommandCollection.Name)]
public sealed class X86ShellUnkernelGuestTests(ITestOutputHelper output)
{
    private const string Prompt = "~ ";
    private const string Allowed = "203.0.113.9";
    private const string Refused = "203.0.113.10";
    private static readonly TimeSpan Boot = TimeSpan.FromSeconds(180);
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(3);
    private static readonly CancellationToken None = CancellationToken.None;

    [SkippableFact]
    public async Task X86_shell_opens_a_pty_session_in_an_unkernel_alpine_vm()
    {
        string pack = PackedGuestSession.RequirePack("alpine-aarch64", "images/alpine-aarch64/build-alpine-aarch64.py");
        string root = Images.PythonTools.RepositoryRoot;
        string unkernel = Environment.GetEnvironmentVariable("OSX86_UNKERNEL_DIR")
            ?? Path.Combine(root, "src", "OsX86.Feature", "wwwroot", "unkernel");
        Skip.IfNot(
            File.Exists(Path.Combine(unkernel, "web.mjs")) && File.Exists(Path.Combine(unkernel, "default.wasm")),
            $"unkernel is not vendored ({unkernel} has no web.mjs and default.wasm): run the vendoring tool, or set OSX86_UNKERNEL_DIR.");
        byte[] manifestBytes = await File.ReadAllBytesAsync(Path.Combine(pack, "manifest.json"));
        ImageManifest manifest = ImageManifest.Parse(Encoding.UTF8.GetString(manifestBytes));
        Assert.Equal(EngineKind.Unkernel, manifest.EngineKind);
        Assert.Equal(BuiltInProfiles.AlpineAarch64.ImageVersion, manifest.Version);
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(manifestBytes));

        await using var server = new StaticFileServer(
        [
            ("/engine/", Path.Combine(root, "src", "OsX86.Feature", "wwwroot", "engine")),
            ("/unkernel/", unkernel),
            ("/storage/", Path.Combine(root, "src", "OsX86.Feature", "wwwroot", "storage")),
            ("/origin/alpine-aarch64/", pack),
            ("/page/", Path.Combine(root, "tests", "OsX86.Tests", "Vm")),
        ]);
        server.Start();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await GuestBrowser.LaunchAsync(playwright);
        await using IBrowserContext context = await browser.NewContextAsync();
        IPage page = await context.NewPageAsync();
        page.Console += (_, message) => output.WriteLine($"[browser {message.Type}] {message.Text}");
        page.PageError += (_, error) => output.WriteLine($"[browser error] {error}");
        PlaywrightWorkerHub hub = await PlaywrightWorkerHub.AttachAsync(page);
        await page.GotoAsync($"{server.BaseUrl}page/vm.html?host=/engine/v86-host.js&unkernel=/engine/unkernel-host.js&storage=/storage/storage-host.js");
        await page.WaitForFunctionAsync("() => typeof window.vm === 'object'");

        var catalog = new ImageCatalog([new KnownImage(manifest.Image, manifest.Version, $"{server.BaseUrl}origin/alpine-aarch64/manifest.json", sha256)]);
        var store = new ImageStore(new PlaywrightStorageWorkerChannel(page, hub));
        // The network (ADR 0004): the test relay answers in memory and never reaches the Internet;
        // the window allows the first destination and refuses the second.
        var relay = new LocalTestRelay().WithHttp(Allowed, 80).WithHttp(Refused, 80);
        var prompt = new InjectedPermissionPrompt(request => request.Host == Refused ? NetworkPermissionAnswer.DenyOnce : NetworkPermissionAnswer.AllowOnce);
        var network = new NetworkHub(new InMemoryNetworkStore(), relay, prompt);
        var options = new VmManagerOptions { StopGrace = Grace };
        await using var manager = new VmManager(new InMemoryVmRegistryStore(), new PlaywrightEngineFactory(page, hub), new StoreBootImageSource(store, catalog), new FixedHostMemory(8L * 1024 * 1024 * 1024), options, network: network);
        manager.BackgroundError += (_, e) => output.WriteLine($"[background error] {e.Data}");
        var states = new List<(VmState State, TimeSpan At)>();
        long start = Stopwatch.GetTimestamp();
        manager.InstanceStateChanged += (_, e) =>
        {
            lock (states)
            {
                states.Add((e.Data.Current, Stopwatch.GetElapsedTime(start)));
            }
        };
        var services = new X86CommandServices(manager, new X86CommandTests.FakeFiles());
        X86Command.ServicesFactory = () => services;
        try
        {
            var created = new StringWriter();
            Assert.Equal(0, await new X86Command().ExecuteAsync(TestAppContext.Terminal(["vm", "create", "--profile", "alpine-aarch64", "Droid"], created, new StringWriter()), None));
            output.WriteLine(created.ToString().TrimEnd());

            var input = new QueueTextReader();
            var terminal = new GuestTerminalWriter();
            var errors = new GuestTerminalWriter();
            start = Stopwatch.GetTimestamp();
            Task<int> shell = new X86Command().ExecuteAsync(TestAppContext.Terminal(["shell"], terminal, errors, input), None).AsTask();
            try
            {
                await terminal.WaitForAsync(Prompt, Boot, shell);
            }
            catch
            {
                output.WriteLine($"x86 shell standard error: {errors.Text}");
                throw;
            }

            output.WriteLine($"x86 shell to the first prompt (download and boot included): {Stopwatch.GetElapsedTime(start).TotalSeconds:0.0} s");
            VmInstance vm = manager.Running().Single();
            Assert.False(vm.HasAgent);
            Assert.DoesNotContain(X86Command.SerialNotice, errors.Text, StringComparison.Ordinal);

            // An aarch64 guest answers on its pty session.
            input.Add("echo arch-$(uname -m)-$((6*7))");
            await terminal.WaitForAsync("arch-aarch64-42", Soon, shell);

            // The guest's connections leave through the relay: allowed, the page comes back; refused, it fails.
            input.Add($"wget -q -T 20 -O - http://{Allowed}/hello && echo fetch-ok");
            await terminal.WaitForAsync($"osx86-test-relay {Allowed}:80 /hello", Soon, shell);
            await terminal.WaitForAsync("fetch-ok", Soon, shell);
            input.Add($"wget -q -T 20 -O - http://{Refused}/ || echo refused-$?");
            await terminal.WaitForAsync("refused-", Soon, shell);
            Assert.DoesNotContain($"osx86-test-relay {Refused}", terminal.Text, StringComparison.Ordinal);

            // Ctrl+C interrupts the program in the foreground, the shell stays.
            input.Add("sleep 600");
            await Task.Delay(1000);
            int mark = terminal.Text.Length;
            long interrupt = Stopwatch.GetTimestamp();
            input.Add(X86Command.InterruptLine);
            await terminal.WaitForAsync(Prompt, Soon, shell, mark);
            output.WriteLine($"Ctrl+C to the next prompt: {Stopwatch.GetElapsedTime(interrupt).TotalMilliseconds:0} ms");
            input.Add("echo status-$?");
            await terminal.WaitForAsync("status-130", Soon, shell);

            // exit gives its code back; the shell was the last application: the VM stops after the grace.
            input.Add("exit 5");
            Assert.Equal(5, await shell.WaitAsync(Soon));
            TimeSpan exited = Stopwatch.GetElapsedTime(start);
            // Standard error only says that the image was downloaded.
            Assert.All(
                errors.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries),
                line => Assert.Contains("alpine-aarch64 0.1.0", line, StringComparison.Ordinal));
            Assert.Equal(0, vm.Applications);
            long deadline = Stopwatch.GetTimestamp();
            while (vm.State != VmState.Stopped)
            {
                Assert.True(Stopwatch.GetElapsedTime(deadline) < Grace + Soon, "the VM did not stop after the grace");
                await Task.Delay(100);
            }

            TimeSpan stopping;
            lock (states)
            {
                stopping = states.Last(s => s.State == VmState.Stopping).At;
            }

            Assert.True(stopping - exited >= Grace - TimeSpan.FromMilliseconds(200), "the VM stopped before the grace");
            output.WriteLine(terminal.Text);
        }
        finally
        {
            X86Command.ServicesFactory = static () => X86Runtime.Services;
        }
    }

    /// <summary>A standard output the test reads while the command writes it.</summary>
    private sealed class GuestTerminalWriter : TextWriter
    {
        private readonly StringBuilder _text = new();
        private readonly Lock _lock = new();

        public override Encoding Encoding => Encoding.UTF8;

        public string Text
        {
            get
            {
                lock (_lock)
                {
                    return _text.ToString();
                }
            }
        }

        public override void Write(char value)
        {
            lock (_lock)
            {
                _text.Append(value);
            }
        }

        public override void Write(string? value)
        {
            lock (_lock)
            {
                _text.Append(value);
            }
        }

        public override Task WriteAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                _text.Append(buffer.Span);
            }

            return Task.CompletedTask;
        }

        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                _text.Append(buffer.Span).Append('\n');
            }

            return Task.CompletedTask;
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task WaitForAsync(string needle, TimeSpan timeout, Task<int> command, int from = 0)
        {
            long start = Stopwatch.GetTimestamp();
            while (Text.IndexOf(needle, Math.Min(from, Text.Length), StringComparison.Ordinal) < 0)
            {
                Assert.False(command.IsCompleted, $"the command ended ({(command.IsCompletedSuccessfully ? command.Result.ToString() : command.Exception?.Message)}) before {needle.Trim()}; output: {Text}");
                Assert.True(Stopwatch.GetElapsedTime(start) < timeout, $"timed out waiting for {needle.Trim()}; output: {Text}");
                await Task.Delay(50);
            }
        }
    }
}
