namespace LocalExile.Client.Host.Native;

/// <summary>Whole instructions at <paramref name="Address"/>, expected there now, and as many bytes to put in their place.</summary>
public sealed record CodePatch(nint Address, byte[] Expected, byte[] Bytes);

/// <summary>A refused <see cref="INativeBridge.PatchCode"/>; nothing was changed.</summary>
internal sealed class CodePatchException(NmStatus status) : InvalidOperationException($"nm_patch_code failed: {status}")
{
    /// <summary>Whether the same call can work later: suspending the threads or unlocking the pages failed.</summary>
    public bool CanPass { get; } = status == NmStatus.ErrAllocFailed;
}
