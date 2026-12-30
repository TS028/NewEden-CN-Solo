using System.Security.Cryptography;

namespace Eden.Server.Authentication;

// Shared by the local one-click launcher and its development login helper.
internal static class SoloHudBuild
{
    internal const string CodeHash = "82B39EFB1F473DB6A0317F4A2CCD569B5D7A6D12D54EE9F5EE9292AA07626780";
    internal const string Marker = ".eden-solo-hud";

    internal static string? ExpectedCode(string root)
    {
        if (!File.Exists(Path.Combine(root, Marker)))
        {
            return null;
        }
        if (!File.Exists(Path.Combine(root, ".eden-build-3662168")))
        {
            throw new InvalidDataException("Select the isolated Build 3662168 client.");
        }
        return CodeHash;
    }

    internal static string? Verify(string root)
    {
        string? code = ExpectedCode(root);
        if (code is not null)
        {
            using var stream = File.OpenRead(Path.Combine(root, "tq", "code.ccp"));
            if (Convert.ToHexString(SHA256.HashData(stream)) != code)
            {
                throw new InvalidDataException("The installed Eden HUD archive does not match this release.");
            }
        }
        return code;
    }
}
