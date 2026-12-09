using System.Text.Json;
using Microsoft.Playwright;
using OsX86.Storage;
using Xunit.Abstractions;

namespace OsX86.Tests.Storage;

/// <summary>
/// The `guest` test of Kazo Droid work item 3 (ADR 0003): in a real browser, the storage worker
/// imports a .x86pack of 1 GiB the user chose (an &lt;input type=file&gt;), checks every 32 MiB chunk
/// against the manifest while it copies, and the image verifies in place; the same pack altered by
/// one byte is refused with <c>chunk-integrity</c> and leaves nothing behind; a personal import
/// goes under the user's directory and not among the shared images. Size: OSX86_IMPORT_TEST_MIB
/// (default 1024). Skipped with a message when no browser can be launched.
/// </summary>
[Trait("Category", "guest")]
public sealed class ImageImportTests(ITestOutputHelper output) : IDisposable
{
    private const int ImportTimeoutMs = 900_000;
    private const string User = "0123456789abcdef0123456789abcdef";
    private readonly string _directory = Directory.CreateTempSubdirectory("osx86-import-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [SkippableFact]
    public async Task A_pack_of_one_gigabyte_imports_verified_and_an_altered_one_is_refused()
    {
        string root = RepositoryRoot();
        long size = (long.TryParse(Environment.GetEnvironmentVariable("OSX86_IMPORT_TEST_MIB"), out long mib) && mib > 0 ? mib : 1024) * 1024 * 1024 + 4096;
        TestPacks.Pack pack = TestPacks.Write(Path.Combine(_directory, "import-test.x86pack"), "import-test", "1.0.0", size);
        output.WriteLine($"Pack: {pack.FileLength} bytes, {pack.ChunkCount} chunks; {new DriveInfo(_directory).AvailableFreeSpace / (1024 * 1024)} MiB free on the disk of {_directory}");

        await using var server = new ChunkImageServer(
        [
            ("/storage/", Path.Combine(root, "src", "OsX86.Feature", "wwwroot", "storage")),
            ("/page/", Path.Combine(root, "tests", "OsX86.Tests", "Storage")),
        ], 4096);
        server.Start();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowserContext context = await LaunchAsync(playwright);
        IPage page = await context.NewPageAsync();
        page.Console += (_, message) => output.WriteLine($"[browser {message.Type}] {message.Text}");
        page.PageError += (_, error) => output.WriteLine($"[browser error] {error}");
        page.SetDefaultTimeout(ImportTimeoutMs);
        await page.GotoAsync($"{server.BaseUrl}page/storage.html?host=/storage/storage-host.js");
        await page.WaitForFunctionAsync("() => typeof window.storage === 'object'");

        // 1. The manifest read from the pack is the one written in it, before anything is copied.
        await page.SetInputFilesAsync("#pack", pack.Path);
        JsonElement read = await page.EvaluateAsync<JsonElement>("() => window.storage.readPack()");
        Assert.Equal(pack.ManifestText, read.GetProperty("text").GetString());
        Assert.Empty((await page.EvaluateAsync<JsonElement>("() => window.storage.list()")).GetProperty("images").EnumerateArray());

        // 2. Shared import: every chunk checked while copied, the image verifies and lists complete.
        JsonElement imported = await page.EvaluateAsync<JsonElement>("() => window.storage.importPack()");
        Assert.False(imported.TryGetProperty("error", out JsonElement error), $"import refused: {imported}");
        output.WriteLine($"Import: {imported.GetProperty("seconds").GetDouble():F1} s");
        Assert.True(imported.GetProperty("bytesOnDisk").GetInt64() >= size);
        JsonElement last = imported.GetProperty("progress").EnumerateArray().Last();
        Assert.Equal(pack.ChunkCount, last.GetProperty("chunksVerified").GetInt32());
        Assert.Equal(size, last.GetProperty("bytesVerified").GetInt64());
        JsonElement verified = await page.EvaluateAsync<JsonElement>("() => window.storage.verify('import-test', '1.0.0')");
        Assert.Equal(pack.ChunkCount, verified.GetProperty("chunksTotal").GetInt32());
        Assert.Equal(0, verified.GetProperty("bad").GetArrayLength());
        JsonElement entry = Assert.Single((await page.EvaluateAsync<JsonElement>("() => window.storage.list()")).GetProperty("images").EnumerateArray());
        Assert.True(entry.GetProperty("complete").GetBoolean());
        Assert.Equal(size, entry.GetProperty("size").GetInt64());
        JsonElement state = await page.EvaluateAsync<JsonElement>("() => window.storage.readState('import-test', '1.0.0')");
        Assert.Equal(pack.ChunkCount, state.GetProperty("verified").GetArrayLength());
        await page.EvaluateAsync("() => window.storage.delete('import-test', '1.0.0')");

        // 3. One byte changed in the middle of the pack (inside a chunk): refused, nothing left behind.
        string altered = TestPacks.Alter(pack, Path.Combine(_directory, "altered.x86pack"), pack.FileLength / 2);
        await page.SetInputFilesAsync("#pack", altered);
        JsonElement refused = await page.EvaluateAsync<JsonElement>("() => window.storage.importPack()");
        output.WriteLine($"Altered pack: {refused}");
        Assert.Equal(StorageErrorCodes.ChunkIntegrity, refused.GetProperty("error").GetString());
        Assert.Empty((await page.EvaluateAsync<JsonElement>("() => window.storage.list()")).GetProperty("images").EnumerateArray());
        Assert.False(await page.EvaluateAsync<bool>($"() => window.storage.opfsExists('{StorageLayout.ImagesDirectory}/import-test/1.0.0/{StorageLayout.ManifestFileName}')"));

        // 4. A file that is not a zip is refused before anything is written.
        string notAPack = Path.Combine(_directory, "not-a-pack.x86pack");
        await File.WriteAllTextAsync(notAPack, "not a zip");
        await page.SetInputFilesAsync("#pack", notAPack);
        Assert.Equal(StorageErrorCodes.PackInvalid, (await page.EvaluateAsync<JsonElement>("() => window.storage.readPack()")).GetProperty("error").GetString());

        // 5. Personal import: under the user's directory, not among the shared images.
        await page.SetInputFilesAsync("#pack", pack.Path);
        JsonElement personal = await page.EvaluateAsync<JsonElement>($"() => window.storage.importPack({{ user: '{User}' }})");
        Assert.False(personal.TryGetProperty("error", out error), $"personal import refused: {personal}");
        Assert.Empty((await page.EvaluateAsync<JsonElement>("() => window.storage.list()")).GetProperty("images").EnumerateArray());
        Assert.Single((await page.EvaluateAsync<JsonElement>($"() => window.storage.listFor('{User}')")).GetProperty("images").EnumerateArray());
        string personalManifest = $"{StorageLayout.UserImagesDirectory(Guid.Parse(User))}/import-test/1.0.0/{StorageLayout.ManifestFileName}";
        Assert.True(await page.EvaluateAsync<bool>($"() => window.storage.opfsExists('{personalManifest}')"));
        JsonElement personalVerified = await page.EvaluateAsync<JsonElement>($"() => window.storage.verify('import-test', '1.0.0', '{User}')");
        Assert.Equal(0, personalVerified.GetProperty("bad").GetArrayLength());
        await page.EvaluateAsync($"() => window.storage.deleteFor('import-test', '1.0.0', '{User}')");
        Assert.Empty((await page.EvaluateAsync<JsonElement>($"() => window.storage.listFor('{User}')")).GetProperty("images").EnumerateArray());

        // 6. A pack made by images/tools/make-x86pack.py from the same directory imports too.
        string? made = MakeWithTool(root, pack);
        if (made is null)
        {
            output.WriteLine("python3 not found: the make-x86pack.py step is skipped");
            return;
        }

        await page.SetInputFilesAsync("#pack", made);
        JsonElement fromTool = await page.EvaluateAsync<JsonElement>("() => window.storage.importPack()");
        Assert.False(fromTool.TryGetProperty("error", out error), $"tool pack refused: {fromTool}");
        Assert.Equal(0, (await page.EvaluateAsync<JsonElement>("() => window.storage.verify('import-test', '1.0.0')")).GetProperty("bad").GetArrayLength());
        await page.EvaluateAsync("() => window.storage.delete('import-test', '1.0.0')");
    }

    [SkippableFact]
    public async Task A_vm_gets_one_data_disk_that_keeps_its_data_and_goes_with_its_layers()
    {
        string root = RepositoryRoot();
        await using var server = new ChunkImageServer(
        [
            ("/storage/", Path.Combine(root, "src", "OsX86.Feature", "wwwroot", "storage")),
            ("/page/", Path.Combine(root, "tests", "OsX86.Tests", "Storage")),
        ], 4096);
        server.Start();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowserContext context = await LaunchAsync(playwright);
        IPage page = await context.NewPageAsync();
        await page.GotoAsync($"{server.BaseUrl}page/storage.html?host=/storage/storage-host.js");
        await page.WaitForFunctionAsync("() => typeof window.storage === 'object'");
        const long Size = 256L * 1024 * 1024;

        JsonElement created = await page.EvaluateAsync<JsonElement>($"() => window.storage.createDataDisk('vm-test', {Size})");
        Assert.True(created.GetProperty("created").GetBoolean(), created.ToString());
        Assert.Equal(Size, created.GetProperty("bytes").GetInt64());
        await page.EvaluateAsync($"() => window.storage.opfsWrite('{StorageLayout.LayersDirectory}/vm-test/marker.txt', 'x')");

        // A second call keeps the disk as it is, whatever size it asks.
        JsonElement again = await page.EvaluateAsync<JsonElement>($"() => window.storage.createDataDisk('vm-test', {Size * 2})");
        Assert.False(again.GetProperty("created").GetBoolean());
        Assert.Equal(Size, again.GetProperty("bytes").GetInt64());

        JsonElement layer = Assert.Single((await page.EvaluateAsync<JsonElement>("() => window.storage.listLayers('vm-test')")).EnumerateArray());
        Assert.Equal(StorageLayout.DataDiskName, layer.GetProperty("disk").GetString());
        Assert.Equal(StoredObjectKind.Disk, StoredObjectMetadata.Parse(layer.GetProperty("metadata").GetString()!).Kind);
        Assert.Equal("protocol", (await page.EvaluateAsync<JsonElement>("() => window.storage.createDataDisk('vm-other', 1000)")).GetProperty("error").GetString());

        // Deleting the VM's layers deletes its data disk.
        await page.EvaluateAsync("() => window.storage.deleteLayers('vm-test')");
        Assert.Empty((await page.EvaluateAsync<JsonElement>("() => window.storage.listLayers('vm-test')")).EnumerateArray());
        Assert.False(await page.EvaluateAsync<bool>($"() => window.storage.opfsExists('{StorageLayout.DataDiskPath("vm-test")}')"));
    }

    /// <summary>Extracts the pack to a directory and runs make-x86pack.py on it; null without python3.</summary>
    private string? MakeWithTool(string root, TestPacks.Pack pack)
    {
        string source = Path.Combine(_directory, "pack-directory");
        System.IO.Compression.ZipFile.ExtractToDirectory(pack.Path, source);
        File.Delete(pack.Path); // keep the disk use at two packs
        string made = Path.Combine(_directory, "made.x86pack");
        var start = new System.Diagnostics.ProcessStartInfo("python3") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string argument in new[] { "-I", Path.Combine(root, "images", "tools", "make-x86pack.py"), source, made })
        {
            start.ArgumentList.Add(argument);
        }

        System.Diagnostics.Process process;
        try
        {
            process = System.Diagnostics.Process.Start(start)!;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }

        using (process)
        {
            string errors = process.StandardError.ReadToEnd();
            output.WriteLine(process.StandardOutput.ReadToEnd() + errors);
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, $"make-x86pack.py failed: {errors}");
        }

        Directory.Delete(source, recursive: true);
        return made;
    }

    /// <summary>
    /// A persistent context, so that the OPFS is on the disk as in real use: the OPFS of a
    /// non-persistent context lives in memory, and on a CI runner a write near 1 GiB fails there
    /// with "no space" (the sync handle answers 2^32 - 8 bytes written, base::File's NO_SPACE).
    /// </summary>
    private async Task<IBrowserContext> LaunchAsync(IPlaywright playwright)
    {
        string? configured = Environment.GetEnvironmentVariable("OSX86_BROWSER_CHANNEL");
        string?[] channels = configured is null ? [null, "chrome", "msedge"] : [configured == "chromium" ? null : configured];
        var failures = new List<string>();
        foreach (string? channel in channels)
        {
            try
            {
                return await playwright.Chromium.LaunchPersistentContextAsync(
                    Path.Combine(_directory, "profile-" + Guid.NewGuid().ToString("N")),
                    new BrowserTypeLaunchPersistentContextOptions { Headless = true, Channel = channel });
            }
            catch (PlaywrightException exception)
            {
                failures.Add($"{channel ?? "chromium"}: {exception.Message.Split('\n')[0]}");
            }
        }

        output.WriteLine(string.Join("; ", failures));
        Skip.If(true, "No Chromium-based browser could be launched (set OSX86_BROWSER_CHANNEL): " + string.Join("; ", failures));
        throw new InvalidOperationException("unreachable");
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OsX86.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("OsX86.sln not found above the test directory");
    }
}
