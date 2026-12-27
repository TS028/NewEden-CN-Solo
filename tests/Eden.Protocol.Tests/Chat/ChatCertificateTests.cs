using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Eden.Server.Chat;
using Eden.World.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Eden.Protocol.Tests.Chat;

public sealed class ChatCertificateTests
{
    [Fact]
    public void SwitchingWorldsReplacesOnlyThePreparedCopiesLocalChatRoot()
    {
        using TestWorld original = new();
        using TestWorld next = new();
        var oldHost = original.Services.GetRequiredService<ChatCertificate>();
        var newHost = next.Services.GetRequiredService<ChatCertificate>();
        string root = Path.Combine(Path.GetDirectoryName(original.Path)!, "switch-client");
        string bundle = Path.Combine(root, "tq", "bin64", "packages", "certifi", "cacert.pem");
        Directory.CreateDirectory(Path.GetDirectoryName(bundle)!);
        File.WriteAllText(Path.Combine(root, ".eden-client-ready"), "3662168");
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new("CN=Eden Chat", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var unrelated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        string prefix = "# unrelated certificate with the same name\r\n" + unrelated.ExportCertificatePem() + "\r\n";
        string suffix = "# preserved tail\n";
        File.WriteAllText(bundle, prefix + oldHost.PublicPem + "\r\n" + newHost.PublicPem + "\n" + suffix);

        string hash = newHost.TrustClient(root);
        string expected = prefix + newHost.PublicPem + "\r\n\n" + suffix;
        Assert.Equal(expected, File.ReadAllText(bundle));
        Assert.Equal(hash, newHost.TrustClient(root));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(bundle))), hash);
        oldHost.TrustClient(root);
        Assert.Equal(prefix + oldHost.PublicPem + "\r\n\n" + suffix, File.ReadAllText(bundle));
        Assert.Equal(hash, newHost.TrustClient(root));
        Assert.Equal(expected, File.ReadAllText(bundle));
    }

    [Fact]
    public void HostRestartRetainsTheSamePublicCertificateAndPreparedClientTrustIsIdempotent()
    {
        using TestWorld world = new();
        var first = world.Services.GetRequiredService<ChatCertificate>();
        using ChatCertificate reopened = new(new WorldDatabase(world.Path), TimeProvider.System);
        Assert.Equal(first.PublicPem, reopened.PublicPem);
        Assert.True(reopened.Certificate.HasPrivateKey);
        Assert.DoesNotContain("PRIVATE KEY", first.PublicPem);
        string root = Path.Combine(Path.GetDirectoryName(world.Path)!, "prepared-client");
        string bundle = Path.Combine(root, "tq", "bin64", "packages", "certifi", "cacert.pem");
        Directory.CreateDirectory(Path.GetDirectoryName(bundle)!);
        File.WriteAllText(bundle, "existing public roots\n");
        Assert.Throws<InvalidDataException>(() => first.TrustClient(root));
        Assert.Equal("existing public roots\n", File.ReadAllText(bundle));
        File.WriteAllText(Path.Combine(root, ".eden-client-ready"), "3662168");
        string hash = first.TrustClient(root);
        string updated = File.ReadAllText(bundle);
        Assert.StartsWith("existing public roots\n", updated);
        Assert.Contains(first.PublicPem, updated);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(bundle))), hash);
        Assert.Equal(hash, reopened.TrustClient(root));
        Assert.Equal(updated, File.ReadAllText(bundle));
    }
}
