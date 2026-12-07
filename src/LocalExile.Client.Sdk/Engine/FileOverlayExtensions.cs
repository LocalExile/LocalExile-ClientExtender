namespace LocalExile.Client.Sdk.Engine;

/// <summary>
/// Optional capability interface implemented by <see cref="IFileOverlayService"/> providers
/// that can read un-overlaid stock files from the running 3.29 client's GGPK/bundle archive.
/// </summary>
public interface IStockFileProvider
{
    /// <summary>
    /// Reads a stock game file directly from the underlying 3.29 game archive, bypassing overlays.
    /// Returns <c>null</c> if unavailable or when not running in a live client.
    /// </summary>
    /// <param name="virtualPath">Virtual game path (relative paths containing <c>..</c> are rejected).</param>
    byte[]? ReadStockGameFile(string virtualPath);
}

/// <summary>
/// Optional capability interface implemented by <see cref="IFileOverlayService"/> providers that can
/// decompress Oodle-compressed game data (for example bundle chunks) with the running client's own decoder,
/// so mods can read game data without raw memory access. Prefer the
/// <see cref="FileOverlayServiceExtensions"/> helpers, which validate arguments and report availability.
/// </summary>
public interface IGameDataDecompressor
{
    /// <summary>Whether <see cref="DecompressOodle"/> can run (a live, verified client build).</summary>
    bool CanDecompressOodle { get; }

    /// <summary>
    /// Decompresses one Oodle block into exactly <paramref name="output"/>.Length bytes. Safe to call from any thread.
    /// The game's decoder does not check CRCs: success means the stream was well formed and had the expected size,
    /// not that the content is intact; check hashes when that matters.
    /// </summary>
    /// <param name="compressed">Compressed bytes (1..<see cref="FileOverlayServiceExtensions.MaxOodleDecompressedSize"/>).</param>
    /// <param name="output">Destination; its length is the exact decompressed size (1..<see cref="FileOverlayServiceExtensions.MaxOodleDecompressedSize"/>).</param>
    /// <exception cref="ArgumentOutOfRangeException">A buffer is empty or larger than the limit.</exception>
    /// <exception cref="NotSupportedException">Decompression is unavailable on this client.</exception>
    /// <exception cref="InvalidDataException">The data is not a valid Oodle stream or did not decompress to exactly <paramref name="output"/>.Length bytes; <paramref name="output"/> contents are then unspecified.</exception>
    /// <exception cref="InvalidOperationException">The game's decoder faulted (decompression is then disabled for the rest of the session), or native buffers could not be allocated; <c>CanDecompressOodle</c> tells the two apart.</exception>
    void DecompressOodle(ReadOnlySpan<byte> compressed, Span<byte> output);
}

/// <summary>
/// SDK <c>0.2.0</c> extension helpers for <see cref="IFileOverlayService"/>.
/// </summary>
public static class FileOverlayServiceExtensions
{
    /// <summary>Largest decompressed (and compressed) size accepted by <see cref="DecompressOodle(IFileOverlayService, ReadOnlySpan{byte}, Span{byte})"/>: 16 MiB.</summary>
    public const int MaxOodleDecompressedSize = 16 * 1024 * 1024;

    /// <summary>
    /// Whether <paramref name="files"/> can decompress Oodle game data with the running client's decoder.
    /// </summary>
    /// <param name="files">The file overlay service.</param>
    public static bool CanDecompressOodle(this IFileOverlayService files)
    {
        ArgumentNullException.ThrowIfNull(files);
        return files is IGameDataDecompressor { CanDecompressOodle: true };
    }

    /// <summary>
    /// Decompresses one Oodle block (for example a bundle chunk) with the running client's own decoder.
    /// Success does not prove the content is intact (no CRC check); check hashes when that matters.
    /// </summary>
    /// <param name="files">The file overlay service.</param>
    /// <param name="compressed">Compressed bytes (1..<see cref="MaxOodleDecompressedSize"/>).</param>
    /// <param name="output">Destination; its length is the exact decompressed size (1..<see cref="MaxOodleDecompressedSize"/>).</param>
    /// <exception cref="ArgumentOutOfRangeException">A buffer is empty or larger than <see cref="MaxOodleDecompressedSize"/>.</exception>
    /// <exception cref="NotSupportedException">Decompression is unavailable (see <see cref="CanDecompressOodle"/>).</exception>
    /// <exception cref="InvalidDataException">The data is not a valid Oodle stream or did not decompress to exactly <paramref name="output"/>.Length bytes.</exception>
    /// <exception cref="InvalidOperationException">The game's decoder faulted (decompression is then disabled for the rest of the session), or native buffers could not be allocated; <c>CanDecompressOodle</c> tells the two apart.</exception>
    public static void DecompressOodle(this IFileOverlayService files, ReadOnlySpan<byte> compressed, Span<byte> output)
    {
        ArgumentNullException.ThrowIfNull(files);
        ValidateOodleSize(compressed.Length, nameof(compressed));
        ValidateOodleSize(output.Length, nameof(output));
        if (files is not IGameDataDecompressor { CanDecompressOodle: true } decompressor)
        {
            throw new NotSupportedException("Oodle decompression is not available on this client.");
        }

        decompressor.DecompressOodle(compressed, output);
    }

    /// <summary>
    /// Decompresses one Oodle block into a new array of exactly <paramref name="decompressedSize"/> bytes.
    /// </summary>
    /// <param name="files">The file overlay service.</param>
    /// <param name="compressed">Compressed bytes (1..<see cref="MaxOodleDecompressedSize"/>).</param>
    /// <param name="decompressedSize">Exact decompressed size (1..<see cref="MaxOodleDecompressedSize"/>).</param>
    /// <returns>The decompressed bytes.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A size is not positive or larger than <see cref="MaxOodleDecompressedSize"/>.</exception>
    /// <exception cref="NotSupportedException">Decompression is unavailable (see <see cref="CanDecompressOodle"/>).</exception>
    /// <exception cref="InvalidDataException">The data is not a valid Oodle stream or did not decompress to exactly <paramref name="decompressedSize"/> bytes.</exception>
    /// <exception cref="InvalidOperationException">The game's decoder faulted (decompression is then disabled for the rest of the session), or native buffers could not be allocated; <c>CanDecompressOodle</c> tells the two apart.</exception>
    public static byte[] DecompressOodle(this IFileOverlayService files, ReadOnlySpan<byte> compressed, int decompressedSize)
    {
        ArgumentNullException.ThrowIfNull(files);
        ValidateOodleSize(compressed.Length, nameof(compressed));
        ValidateOodleSize(decompressedSize, nameof(decompressedSize));
        if (!files.CanDecompressOodle())
        {
            throw new NotSupportedException("Oodle decompression is not available on this client.");
        }

        byte[] output = new byte[decompressedSize];
        files.DecompressOodle(compressed, output.AsSpan());
        return output;
    }

    private static void ValidateOodleSize(int size, string paramName)
    {
        if (size <= 0 || size > MaxOodleDecompressedSize)
        {
            throw new ArgumentOutOfRangeException(paramName, size, $"Size must be 1..{MaxOodleDecompressedSize} bytes.");
        }
    }

    /// <summary>
    /// Reads a stock game file directly from the underlying 3.29 client archive via <see cref="IStockFileProvider"/>.
    /// </summary>
    /// <param name="files">The file overlay service.</param>
    /// <param name="virtualPath">Virtual game path to read.</param>
    /// <returns>The stock file bytes, or <c>null</c> if absent or unsupported.</returns>
    public static byte[]? ReadStockGameFile(this IFileOverlayService files, string virtualPath)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        return files is IStockFileProvider provider ? provider.ReadStockGameFile(virtualPath) : null;
    }

    /// <summary>
    /// Invalidates any cached engine representation of <paramref name="virtualPath"/> (for hot-reloading assets).
    /// </summary>
    /// <param name="files">The file overlay service.</param>
    /// <param name="virtualPath">Virtual game path to invalidate.</param>
    public static void InvalidateCachedAsset(this IFileOverlayService files, string virtualPath)
    {
        ArgumentNullException.ThrowIfNull(files);
        files.Invalidate(virtualPath);
    }
}
