using System.Security.Cryptography;

namespace PacmanManager.Packages;

/// <summary>
/// A package file received for publishing, together with what one pass over its bytes measured.
/// </summary>
/// <remarks>
/// The checksums are computed over the bytes received rather than read back from libalpm on
/// purpose. libalpm fills its checksum fields from a sync database entry, and a package loaded off
/// disk has no such entry, so both come back null — reading them would store a null for every
/// package published. The SHA-256 is the one that has to match the repository database, since
/// <c>repo-add</c> records it there and a pacman client verifies against it. Pacman 7's
/// <c>repo-add</c> no longer writes <c>%MD5SUM%</c> at all; the MD5 is kept because the same pass
/// produces it for free and older tooling still asks for it.
/// </remarks>
/// <param name="Path">Where the received file is.</param>
/// <param name="Sha256Sum">Hex encoded SHA-256 of the file's bytes.</param>
/// <param name="Md5Sum">Hex encoded MD5 of the same bytes.</param>
/// <param name="ByteCount">The length of the file in bytes.</param>
public sealed record PackageUpload(string Path, string Sha256Sum, string Md5Sum, long ByteCount)
{
    private const int BufferSize = 81920;

    /// <summary>
    /// Measures a file already received, in one pass over its bytes.
    /// </summary>
    /// <param name="path">Where the file is.</param>
    /// <param name="content">The file's contents, read from its current position to the end.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The upload, with its checksums and length.</returns>
    public static async Task<PackageUpload> MeasureAsync(
        string path,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

        var buffer = new byte[BufferSize];
        long byteCount = 0;
        int read;
        while ((read = await content.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            sha256.AppendData(buffer, 0, read);
            md5.AppendData(buffer, 0, read);
            byteCount += read;
        }

        return new PackageUpload(
            path,
            Convert.ToHexStringLower(sha256.GetHashAndReset()),
            Convert.ToHexStringLower(md5.GetHashAndReset()),
            byteCount);
    }
}
