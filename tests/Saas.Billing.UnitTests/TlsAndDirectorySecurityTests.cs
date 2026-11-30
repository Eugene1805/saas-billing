using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Saas.Billing.Application.Ports;
using Saas.Billing.Infrastructure;
using Saas.Billing.Infrastructure.Directory;
using Saas.Billing.Infrastructure.Persistence;
using Saas.Billing.Infrastructure.Persistence.Tenancy;
using SysDirectory = System.IO.Directory;

namespace Saas.Billing.UnitTests;

public sealed class TlsAndDirectorySecurityTests
{
    private sealed class StaticOptionsMonitor(TenantDatabasesOptions currentValue)
        : IOptionsMonitor<TenantDatabasesOptions>
    {
        public TenantDatabasesOptions CurrentValue => currentValue;
        public TenantDatabasesOptions Get(string? name) => currentValue;
        public IDisposable? OnChange(Action<TenantDatabasesOptions, string?> listener) => null;
    }

    [Fact]
    public void BillingDbContext_HasNoPendingModelChanges()
    {
        var options = new DbContextOptionsBuilder<BillingDbContext>()
            .UseNpgsql("Host=localhost;Port=5432;Database=billing;Username=billing_owner;Password=dummy")
            .Options;

        using var dbContext = new BillingDbContext(options);
        Assert.False(dbContext.Database.HasPendingModelChanges());
    }

    [Fact]
    public void RequireVerifyFull_EnforcesCommonCaAndRejectsDowngradesAndPathTraversal()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"vital-bill-trust-{Guid.NewGuid():N}");
        SysDirectory.CreateDirectory(tempRoot);

        try
        {
            var caPath = Path.Combine(tempRoot, "ca.crt");
            var legacyCaPath = Path.Combine(tempRoot, "legacy-lab-ca.crt");
            CreateDummyCaFile(caPath, "CN=Vital Test PG CA");
            CreateDummyCaFile(legacyCaPath, "CN=Vital Legacy PG CA");

            var tenantA = Guid.Parse("10000000-0000-0000-0000-000000000011");
            var tenantB = Guid.Parse("10000000-0000-0000-0000-000000000022");

            var validResolver = CreateResolver(new TenantDatabasesOptions
            {
                RequireVerifyFull = true,
                TrustDirectory = tempRoot,
                CommonCaFileName = "ca.crt",
                Connections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [tenantA.ToString("D")] = $"Host=pg-{tenantA:N}-rw.saas-tenant-databases.svc;Port=5432;Database=billing;Username=billing_owner;Password=p;SslMode=Require",
                    [tenantB.ToString("D")] = $"Host=pg-{tenantB:N}-rw.saas-tenant-databases.svc;Port=5432;Database=billing;Username=billing_owner;Password=p;SslMode=Disable",
                },
            });

            Assert.True(validResolver.TryResolveConnectionString(tenantA, out var resolvedA));
            Assert.Contains("SSL Mode=VerifyFull", resolvedA, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(caPath, resolvedA, StringComparison.Ordinal);

            Assert.False(validResolver.TryResolveConnectionString(tenantB, out _));

            var embeddedRootResolver = CreateResolver(new TenantDatabasesOptions
            {
                RequireVerifyFull = true,
                TrustDirectory = tempRoot,
                CommonCaFileName = "ca.crt",
                Connections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [tenantA.ToString("D")] = $"Host=pg-{tenantA:N}-rw.saas-tenant-databases.svc;Port=5432;Database=billing;Username=billing_owner;Password=p;SslMode=Require;Root Certificate={caPath}",
                    [tenantB.ToString("D")] = $"Host=pg-{tenantB:N}-rw.saas-tenant-databases.svc;Port=5432;Database=billing;Username=billing_owner;Password=p;SslMode=Require;Trust Server Certificate=true",
                },
            });

            Assert.False(embeddedRootResolver.TryResolveConnectionString(tenantA, out _));
            Assert.False(embeddedRootResolver.TryResolveConnectionString(tenantB, out _));

            var traversalResolver = CreateResolver(new TenantDatabasesOptions
            {
                RequireVerifyFull = true,
                TrustDirectory = tempRoot,
                CommonCaFileName = "../ca.crt",
                Connections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [tenantA.ToString("D")] = $"Host=pg-{tenantA:N}-rw.saas-tenant-databases.svc;Port=5432;Database=billing;Username=billing_owner;Password=p;SslMode=Require",
                },
            });
            Assert.False(traversalResolver.TryResolveConnectionString(tenantA, out _));

            var legacyResolver = CreateResolver(new TenantDatabasesOptions
            {
                RequireVerifyFull = true,
                EnforceDestinationPolicy = true,
                TrustDirectory = tempRoot,
                CommonCaFileName = "ca.crt",
                ExpectedDatabaseName = "billing",
                ExpectedUsername = "billing_owner",
                LegacyLabException = new TenantLegacyTlsExceptionOptions
                {
                    Enabled = true,
                    TenantId = tenantA,
                    ExpectedHost = "legacy-lab.internal",
                    CaFileName = "legacy-lab-ca.crt",
                },
                Connections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [tenantA.ToString("D")] = "Host=legacy-lab.internal;Port=5432;Database=billing;Username=billing_owner;Password=p;SslMode=Require",
                    [tenantB.ToString("D")] = "Host=legacy-lab.internal;Port=5432;Database=billing;Username=billing_owner;Password=p;SslMode=Require",
                },
            });

            Assert.True(legacyResolver.TryResolveConnectionString(tenantA, out var legacyCs));
            Assert.Contains(legacyCaPath, legacyCs, StringComparison.Ordinal);
            Assert.False(legacyResolver.TryResolveConnectionString(tenantB, out _));
        }
        finally
        {
            SysDirectory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void EnforceDestinationPolicy_ValidatesHostPortDatabaseAndOwner()
    {
        var tenantId = Guid.Parse("10000000-0000-0000-0000-000000000077");
        var expectedHost = $"pg-{tenantId:N}-rw.saas-tenant-databases.svc";

        var resolver = CreateResolver(new TenantDatabasesOptions
        {
            RequireVerifyFull = false,
            EnforceDestinationPolicy = true,
            ExpectedNamespace = "saas-tenant-databases",
            ServiceDnsSuffix = "svc",
            AllowedPort = 5432,
            ExpectedDatabaseName = "billing",
            ExpectedUsername = "billing_owner",
            Connections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [tenantId.ToString("D")] = $"Host={expectedHost};Port=5432;Database=billing;Username=billing_owner;Password=p",
            },
        });

        Assert.True(resolver.TryResolveConnectionString(tenantId, out _));

        var wrongOwner = CreateResolver(new TenantDatabasesOptions
        {
            EnforceDestinationPolicy = true,
            Connections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [tenantId.ToString("D")] = $"Host={expectedHost};Port=5432;Database=billing;Username=agenda_owner;Password=p",
            },
        });
        Assert.False(wrongOwner.TryResolveConnectionString(tenantId, out _));

        var wrongDb = CreateResolver(new TenantDatabasesOptions
        {
            EnforceDestinationPolicy = true,
            Connections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [tenantId.ToString("D")] = $"Host={expectedHost};Port=5432;Database=identity;Username=billing_owner;Password=p",
            },
        });
        Assert.False(wrongDb.TryResolveConnectionString(tenantId, out _));

        var wrongPort = CreateResolver(new TenantDatabasesOptions
        {
            EnforceDestinationPolicy = true,
            Connections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [tenantId.ToString("D")] = $"Host={expectedHost};Port=5433;Database=billing;Username=billing_owner;Password=p",
            },
        });
        Assert.False(wrongPort.TryResolveConnectionString(tenantId, out _));
    }

    [Fact]
    public void DirectoryGrpcRegistration_EnforcesHttpsAnd32ByteKey()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"vital-bill-dir-cfg-{Guid.NewGuid():N}");
        SysDirectory.CreateDirectory(tempDir);

        try
        {
            var caPath = Path.Combine(tempDir, "dir-ca.crt");
            var keyPath = Path.Combine(tempDir, "dir-key.txt");
            CreateDummyCaFile(caPath, "CN=Identity Test CA");
            File.WriteAllText(keyPath, "billing-dir-service-key-at-least-32-byte");

            var shortKeyConfig = BuildConfig(new Dictionary<string, string?>
            {
                ["Directory:Mode"] = "Grpc",
                ["Directory:GrpcAddress"] = "https://identity-api:8090",
                ["Directory:InternalServiceKey"] = "short-key",
            });
            Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddBillingInfrastructure(shortKeyConfig));

            var insecureUriConfig = BuildConfig(new Dictionary<string, string?>
            {
                ["Directory:Mode"] = "Grpc",
                ["Directory:GrpcAddress"] = "http://identity-api:8090",
                ["Directory:InternalServiceKey"] = "billing-dir-service-key-at-least-32-byte",
            });
            var spInsecure = new ServiceCollection().AddLogging().AddBillingInfrastructure(insecureUriConfig).BuildServiceProvider();
            Assert.Throws<InvalidOperationException>(() => spInsecure.GetRequiredService<IBillingDirectoryPort>());

            var validConfig = BuildConfig(new Dictionary<string, string?>
            {
                ["Directory:Mode"] = "Grpc",
                ["Directory:GrpcAddress"] = "https://identity-api:8090",
                ["Directory:ServerCaCertificatePath"] = caPath,
                ["Directory:InternalServiceKeyFilePath"] = keyPath,
            });
            var services = new ServiceCollection().AddLogging().AddBillingInfrastructure(validConfig);
            using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var port = scope.ServiceProvider.GetRequiredService<IBillingDirectoryPort>();
            Assert.IsType<GrpcBillingDirectoryAdapter>(port);
        }
        finally
        {
            SysDirectory.Delete(tempDir, recursive: true);
        }
    }

    private static IConfiguration BuildConfig(IDictionary<string, string?> extra)
    {
        using var rsa = RSA.Create(2048);
        var baseSettings = new Dictionary<string, string?>
        {
            ["Jwt:Issuer"] = "saas-identity",
            ["Jwt:Audience"] = "vital-saas",
            ["Jwt:PublicKeyPem"] = rsa.ExportSubjectPublicKeyInfoPem(),
            ["Platform:Mode"] = "Local",
            ["AccessControl:Mode"] = "Local",
            ["Clinical:Mode"] = "Local",
            ["Directory:Mode"] = "Local",
        };
        foreach (var kv in extra)
        {
            baseSettings[kv.Key] = kv.Value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(baseSettings).Build();
    }

    private static TenantConnectionResolver CreateResolver(TenantDatabasesOptions options)
    {
        var monitor = new StaticOptionsMonitor(options);
        return new TenantConnectionResolver(monitor, new PostgreSqlTlsTrustResolver(monitor));
    }

    private static void CreateDummyCaFile(string path, string subject)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        var now = DateTimeOffset.UtcNow;
        using var cert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(5));
        File.WriteAllText(path, cert.ExportCertificatePem());
    }
}
