namespace GameLobby;

internal sealed record UpdateManifestAsset(long Size, string Sha256);

internal sealed record UpdatePackage(string Tag, long Size, string Sha256, UpdateManifestAsset? Manifest = null)
{
    internal const long MaximumSize = 512L * 1024 * 1024;
    internal static bool ValidDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    internal bool IsValid() => Size > 0 && Size <= MaximumSize && ValidDigest(Sha256) &&
        ReleaseVersion.TryParse(Tag, out _);
}
