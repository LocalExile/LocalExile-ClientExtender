using System.Text;
using LocalExile.Client.Patcher;
using Xunit;

namespace LocalExile.Client.Patcher.Tests;

public sealed class Batch4PatcherHardeningTests
{
    [Fact]
    public void ReadNullTerminatedAsciiAtRva_ReadsPast512Bytes_AndRejectsUnterminated()
    {
        byte[] peBytes = SyntheticPeBuilder.Build(importedDlls: ["KERNEL32.dll"]);
        Pe32PlusImage image = Pe32PlusImage.Parse(peBytes);
        uint rva = image.ImportDirectory.VirtualAddress;

        // Write a 900-byte NUL-terminated ASCII string into a copy of the section.
        int off = image.RvaToFileOffset(rva, 1024);
        byte[] withLong = (byte[])peBytes.Clone();
        byte[] longStr = Encoding.ASCII.GetBytes(new string('A', 900));
        Array.Copy(longStr, 0, withLong, off, longStr.Length);
        withLong[off + longStr.Length] = 0;
        Pe32PlusImage longImg = Pe32PlusImage.Parse(withLong);
        Assert.Equal(900, longImg.ReadNullTerminatedAsciiAtRva(rva).Length);

        // Unterminated string spanning past maxLen must throw InvalidDataException.
        byte[] unterminated = (byte[])peBytes.Clone();
        Array.Fill(unterminated, (byte)'B', off, Math.Min(64, unterminated.Length - off));
        Pe32PlusImage untermImg = Pe32PlusImage.Parse(unterminated);
        Assert.Throws<InvalidDataException>(() => untermImg.ReadNullTerminatedAsciiAtRva(rva, maxLen: 16));

        // Non-positive maxLen must throw ArgumentOutOfRangeException.
        Assert.Throws<ArgumentOutOfRangeException>(() => longImg.ReadNullTerminatedAsciiAtRva(rva, maxLen: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => longImg.ReadNullTerminatedAsciiAtRva(rva, maxLen: -1));

        // Large maxLen must clamp cleanly without int overflow.
        Assert.Equal(900, longImg.ReadNullTerminatedAsciiAtRva(rva, maxLen: int.MaxValue).Length);
    }
}
