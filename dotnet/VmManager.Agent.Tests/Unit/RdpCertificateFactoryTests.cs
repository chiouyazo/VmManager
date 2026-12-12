using System.Security.Cryptography.X509Certificates;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using VmManager.Agent.Services.Rdp;
using VmManager.Agent.Tests.Infrastructure;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class RdpCertificateFactoryTests : IDisposable
{
    private readonly TestPaths _paths = new TestPaths();
    private readonly CertificateFactory _factory;

    public RdpCertificateFactoryTests()
    {
        _factory = new CertificateFactory(_paths, NullLogger<CertificateFactory>.Instance);
    }

    public void Dispose() => _paths.Dispose();

    private string[] PersistedFiles() =>
        Directory.Exists(Path.Combine(_paths.AppDataDir, "rdp-certs"))
            ? Directory.GetFiles(Path.Combine(_paths.AppDataDir, "rdp-certs"))
            : Array.Empty<string>();

    [Fact]
    public void Unknown_host_gets_default_certificate_and_nothing_is_persisted()
    {
        int before = PersistedFiles().Length;

        X509Certificate2 cert = _factory.GetCertificateForHost("evil.example.com", _ => false);

        cert.Should().BeSameAs(_factory.GetCertificate());
        PersistedFiles().Length.Should().Be(before);
    }

    [Fact]
    public void Known_host_gets_its_own_cached_certificate()
    {
        X509Certificate2 first = _factory.GetCertificateForHost("vm1.lab.local", _ => true);
        X509Certificate2 second = _factory.GetCertificateForHost("VM1.lab.local", _ => false);

        first.Should().NotBeSameAs(_factory.GetCertificate());
        second.Should().BeSameAs(first);
        PersistedFiles().Should().Contain(f => Path.GetFileName(f) == "rdp-vm1.lab.local.pfx");
    }

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("../evil")]
    [InlineData("a\\b")]
    [InlineData("a b")]
    [InlineData("-a.example.com")]
    [InlineData("a..example.com")]
    [InlineData("10.0.0.1")]
    public void Invalid_host_names_never_reach_the_known_host_check(string host)
    {
        bool asked = false;

        X509Certificate2 cert = _factory.GetCertificateForHost(
            host,
            _ =>
            {
                asked = true;
                return true;
            }
        );

        cert.Should().BeSameAs(_factory.GetCertificate());
        asked.Should().BeFalse();
    }

    [Fact]
    public void Cache_is_bounded()
    {
        for (int i = 0; i < CertificateFactory.MaxCachedHosts; i++)
            _factory.GetCertificateForHost($"vm{i}.lab.local", _ => true);
        int filesAtLimit = PersistedFiles().Length;

        X509Certificate2 overflow = _factory.GetCertificateForHost("overflow.lab.local", _ => true);

        overflow.Should().BeSameAs(_factory.GetCertificate());
        PersistedFiles().Length.Should().Be(filesAtLimit);
    }
}
