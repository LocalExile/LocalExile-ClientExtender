namespace LocalExile.Client.Host.Native;

/// <summary>Whole instructions at <paramref name="Address"/>, expected there now, and as many bytes to put in their place.</summary>
public sealed record CodePatch(nint Address, byte[] Expected, byte[] Bytes);
