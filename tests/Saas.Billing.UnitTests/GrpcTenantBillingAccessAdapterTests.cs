using System.Security.Cryptography;
using Grpc.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Saas.Billing.Domain.ValueObjects;
using Saas.Billing.Infrastructure;
using Saas.Billing.Infrastructure.Platform;
using Saas.Contracts.PlatformIdentity.V1;
using Xunit;

namespace Saas.Billing.UnitTests;

public sealed class GrpcTenantBillingAccessAdapterTests
{
    private static readonly string ValidServiceKey = new('k', 32);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Grpc_Response_With_UsesBilling_Maps_State_And_Applicability(bool usesBilling)
    {
        var tenantId = Guid.NewGuid();
        var client = new StubTenantAccessClient(_ => Task.FromResult(new GetTenantAccessStateResponse
        {
            TenantId = tenantId.ToString("D"),
            Slug = "clinica-test",
            Name = "Clínica Test",
            State = Saas.Contracts.PlatformIdentity.V1.TenantOperationalState.Activa,
            MayAuthenticate = true,
            MaxActiveAccounts = 10,
            EvaluatedAtGmt6 = "2026-12-02T12:00:00-06:00",
            UsesBilling = usesBilling
        }));

        var adapter = CreateAdapter(client);
        var result = await adapter.GetByTenantIdAsync(tenantId);

        Assert.True(result.Found);
        Assert.False(result.DependencyUnavailable);
        Assert.NotNull(result.Tenant);
        Assert.Equal(usesBilling, result.Tenant.UsesBilling);
        Assert.True(result.Tenant.MayOperate);
    }

    [Fact]
    public async Task Grpc_Response_Without_UsesBilling_Fails_Closed_As_Unavailable()
    {
        var tenantId = Guid.NewGuid();
        var client = new StubTenantAccessClient(_ => Task.FromResult(new GetTenantAccessStateResponse
        {
            TenantId = tenantId.ToString("D"),
            Slug = "clinica-legacy",
            Name = "Clínica Legacy",
            State = Saas.Contracts.PlatformIdentity.V1.TenantOperationalState.Activa,
            MayAuthenticate = true,
            MaxActiveAccounts = 10,
            EvaluatedAtGmt6 = "2026-12-02T12:00:00-06:00"
            // UsesBilling omitted intentionally
        }));

        var adapter = CreateAdapter(client);
        var result = await adapter.GetByTenantIdAsync(tenantId);

        Assert.False(result.Found);
        Assert.True(result.DependencyUnavailable);
        Assert.Null(result.Tenant);
    }

    [Theory]
    [InlineData(StatusCode.Unavailable)]
    [InlineData(StatusCode.DeadlineExceeded)]
    [InlineData(StatusCode.Unauthenticated)]
    [InlineData(StatusCode.FailedPrecondition)]
    public async Task Grpc_Unavailable_Or_Error_Returns_DependencyUnavailable_Not_UsesBilling_False(StatusCode statusCode)
    {
        var client = new StubTenantAccessClient(_ => throw new RpcException(new Status(statusCode, "error")));
        var adapter = CreateAdapter(client);

        var result = await adapter.GetByTenantIdAsync(Guid.NewGuid());

        Assert.False(result.Found);
        Assert.True(result.DependencyUnavailable);
    }

    [Fact]
    public async Task Grpc_NotFound_Returns_NotFound()
    {
        var client = new StubTenantAccessClient(_ => throw new RpcException(new Status(StatusCode.NotFound, "missing")));
        var adapter = CreateAdapter(client);

        var result = await adapter.GetByTenantIdAsync(Guid.NewGuid());

        Assert.False(result.Found);
        Assert.False(result.DependencyUnavailable);
    }

    [Fact]
    public void Production_Environment_Rejects_Local_Platform_Mode()
    {
        using var rsa = RSA.Create(2048);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:PublicKeyPem"] = rsa.ExportSubjectPublicKeyInfoPem(),
                ["Platform:Mode"] = "Local"
            })
            .Build();

        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() =>
            services.AddBillingInfrastructure(config, isProduction: true));
    }

    private static GrpcTenantBillingAccessAdapter CreateAdapter(TenantAccessService.TenantAccessServiceClient client) =>
        new(
            client,
            Options.Create(new PlatformOptions
            {
                Mode = "Grpc",
                GrpcAddress = "https://platform.internal:8443",
                InternalServiceKey = ValidServiceKey,
                TimeoutSeconds = 5
            }),
            NullLogger<GrpcTenantBillingAccessAdapter>.Instance);

    private sealed class StubTenantAccessClient(
        Func<GetTenantAccessStateRequest, Task<GetTenantAccessStateResponse>> handler)
        : TenantAccessService.TenantAccessServiceClient
    {
        public override AsyncUnaryCall<GetTenantAccessStateResponse> GetTenantAccessStateAsync(
            GetTenantAccessStateRequest request,
            Metadata? headers = null,
            DateTime? deadline = null,
            CancellationToken cancellationToken = default)
        {
            return new AsyncUnaryCall<GetTenantAccessStateResponse>(
                handler(request),
                Task.FromResult(new Metadata()),
                () => Status.DefaultSuccess,
                () => [],
                () => { });
        }
    }
}
