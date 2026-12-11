using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace OsX86.Tests.Storage;

/// <summary>
/// Writes .x86pack files for the import tests (ADR 0003): a stored zip with manifest.json first,
/// then chunk-00000.bin, chunk-00001.bin, ... and a licence file the import ignores. The chunk
/// bytes are pseudo-random from a seed, so a pack of 1 GiB costs a few seconds and no fixture.
/// </summary>
internal static class TestPacks
{
    /// <summary>A pack written by <see cref="Write"/>, with the manifest as written in it.</summary>
    public sealed record Pack(string Path, string ManifestText, long Size, int ChunkCount, long FileLength);

    /// <summary>Writes a pack of <paramref name="size"/> bytes for <paramref name="engine"/> ("v86" or "unkernel").</summary>
    public static Pack Write(string path, string image, string version, long size, string engine = "v86", int chunkSize = 32 * 1024 * 1024, uint seed = 0x2545F491)
    {
        int chunkCount = (int)((size + chunkSize - 1) / chunkSize);
        string chunksFile = path + ".chunks";
        var hashes = new List<string>(chunkCount);
        byte[] buffer = new byte[chunkSize];
        uint state = seed;

        // The chunks go to a side file first: the manifest (their hashes) comes first in the pack.
        using (FileStream chunks = File.Create(chunksFile))
        {
            for (int index = 0; index < chunkCount; index++)
            {
                int length = (int)Math.Min(chunkSize, size - (long)index * chunkSize);
                Fill(buffer.AsSpan(0, length), ref state);
                hashes.Add(Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0, length))));
                chunks.Write(buffer, 0, length);
            }
        }

        string manifest = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["format"] = 1,
            ["image"] = image,
            ["version"] = version,
            ["engine"] = new Dictionary<string, string> { [engine] = "1.0.0" },
            ["size"] = size,
            ["chunkSize"] = chunkSize,
            ["chunks"] = hashes.Select(hash => new Dictionary<string, string> { ["sha256"] = hash }).ToList(),
            ["files"] = new Dictionary<string, object?>
            {
                ["system"] = new Dictionary<string, long> { ["offset"] = 0, ["size"] = size },
            },
        });

        using (FileStream output = File.Create(path))
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create))
        using (FileStream chunks = File.OpenRead(chunksFile))
        {
            WriteEntry(archive, "manifest.json", System.Text.Encoding.UTF8.GetBytes(manifest));
            for (int index = 0; index < chunkCount; index++)
            {
                int length = (int)Math.Min(chunkSize, size - (long)index * chunkSize);
                chunks.ReadExactly(buffer, 0, length);
                WriteEntry(archive, $"chunk-{index:D5}.bin", buffer.AsSpan(0, length));
            }

            WriteEntry(archive, "LICENSES.txt", "Test pack, no licence needed."u8);
        }

        File.Delete(chunksFile);
        return new Pack(path, manifest, size, chunkCount, new FileInfo(path).Length);
    }

    /// <summary>Copies a pack and flips one byte at <paramref name="offset"/> (inside a chunk when it is past the manifest).</summary>
    public static string Alter(Pack pack, string path, long offset)
    {
        File.Copy(pack.Path, path, overwrite: true);
        using FileStream stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite);
        stream.Position = offset;
        int value = stream.ReadByte();
        stream.Position = offset;
        stream.WriteByte((byte)(value ^ 0x5A));
        return path;
    }

    private static void WriteEntry(ZipArchive archive, string name, ReadOnlySpan<byte> bytes)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
        using Stream stream = entry.Open();
        stream.Write(bytes);
    }

    // xorshift32: cheap and deterministic; the stored zip keeps the bytes as they are.
    private static void Fill(Span<byte> span, ref uint state)
    {
        int whole = span.Length & ~3;
        Span<uint> words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(span[..whole]);
        for (int i = 0; i < words.Length; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            words[i] = state;
        }

        for (int i = whole; i < span.Length; i++)
        {
            span[i] = (byte)(state >> (8 * (i & 3)));
        }
    }
}
