namespace OsX86.Interface;

/// <summary>
/// Where an imported image goes (ADR 0003 §3): for the calling user only (decision 128) or for every
/// user of the machine (an administrator's import, 124.4).
/// </summary>
public enum ImageScope
{
    /// <summary>The image of the calling user: no other user sees or boots it (decision 128).</summary>
    Personal = 0,

    /// <summary>An image every user of the machine may boot (124.4: an administrator imports it).</summary>
    Shared = 1,
}

/// <summary>The step an import is at (ADR 0003 §2).</summary>
public enum ImportPhase
{
    /// <summary>Reading the manifest of the pack and checking it; nothing is written yet (decision 169).</summary>
    ReadingManifest = 0,

    /// <summary>Copying the image into the repository, one verified chunk after the other.</summary>
    Copying = 1,

    /// <summary>Every chunk is copied and verified: the image is ready.</summary>
    Completed = 2,
}

/// <summary>How far an import is, reported through <see cref="Ix86.ImportImageAsync"/>'s progress.</summary>
/// <param name="Phase">The step.</param>
/// <param name="BytesCopied">The bytes copied and verified so far.</param>
/// <param name="BytesTotal">The size of the image, 0 until the manifest is read.</param>
public sealed record ImportProgress(ImportPhase Phase, long BytesCopied, long BytesTotal);

/// <summary>An image in the repository of Os-x86, as a client sees it.</summary>
/// <param name="Image">Its identifier (lowercase letters, digits and dashes), such as <c>android</c>.</param>
/// <param name="Version">Its version (a semantic version), from its manifest.</param>
/// <param name="Engine">The engine that boots it: <c>v86</c> or <c>unkernel</c> (ADR 0001).</param>
/// <param name="Size">The size of its payload, in bytes.</param>
/// <param name="Scope">Whose image it is.</param>
public sealed record ImageSummary(string Image, string Version, string Engine, long Size, ImageScope Scope);
