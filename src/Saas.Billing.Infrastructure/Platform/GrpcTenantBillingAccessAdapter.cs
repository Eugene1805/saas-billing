using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Saas.Billing.Application.Ports;
using Saas.Billing.Domain.ValueObjects;
using Saas.Contracts.PlatformIdentity.V1;
using DomainState = Saas.Billing.Domain.ValueObjects.TenantOperationalState;
using ProtoState = Saas.Contracts.PlatformIdentity.V1.TenantOperationalState;

namespace Saas.Billing.Infrastructure.Platform;

internal sealed class GrpcTenantBillingAccessAdapter(
    TenantAccessService.TenantAccessServiceClient client,
    IOptions<PlatformOptions> optionsAccessor,
    ILogger<GrpcTenantBillingAccessAdapter> logger) : ITenantBillingAccessPort
{
    public async Task<TenantBillingLookupResult> GetByTenantIdAsync(
        Guid tenantId,
        CancellationToken cancellationToken = default)
    {
        if (tenantId == Guid.Empty)
        {
            return TenantBillingLookupResult.NotFound();
        }

        var opts = optionsAccessor.Value;
        if (opts.SimulateUnavailable)
        {
            return TenantBillingLookupResult.Unavailable();
        }

        var resolvedKey = opts.ResolveInternalServiceKey();
        if (string.IsNullOrWhiteSpace(resolvedKey))
        {
            logger.LogError("Platform:InternalServiceKey is missing for gRPC GetTenantAccessState.");
            return TenantBillingLookupResult.Unavailable();
        }

        var headers = new Metadata
        {
            { "x-internal-service-key", resolvedKey }
        };
        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(1, opts.TimeoutSeconds));
        var request = new GetTenantAccessStateRequest
        {
            TenantId = tenantId.ToString("D")
        };

        try
        {
            var response = await client.GetTenantAccessStateAsync(
                request,
                headers,
                deadline,
                cancellationToken).ResponseAsync;

            return ValidateAndMapResponse(tenantId, response);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
        {
            return TenantBillingLookupResult.NotFound();
        }
        catch (RpcException ex)
        {
            logger.LogWarning(
                "Platform gRPC GetTenantAccessState failed closed (TenantId={TenantId}, StatusCode={StatusCode}).",
                tenantId,
                ex.StatusCode);
            return TenantBillingLookupResult.Unavailable();
        }
    }

    private TenantBillingLookupResult ValidateAndMapResponse(
        Guid requestedTenantId,
        GetTenantAccessStateResponse response)
    {
        if (!Guid.TryParse(response.TenantId, out var responseTenantId)
            || responseTenantId != requestedTenantId)
        {
            logger.LogWarning(
                "Platform gRPC returned mismatched TenantId for RequestedTenantId={TenantId}. Failing closed.",
                requestedTenantId);
            return TenantBillingLookupResult.Unavailable();
        }

        if (!response.HasUsesBilling)
        {
            logger.LogWarning(
                "Platform gRPC omitted uses_billing for TenantId={TenantId}. Failing closed as Unavailable.",
                requestedTenantId);
            return TenantBillingLookupResult.Unavailable();
        }

        if (!TryMapState(response.State, out var operationalState))
        {
            logger.LogWarning(
                "Platform gRPC returned unspecified operational state for TenantId={TenantId}. Failing closed.",
                requestedTenantId);
            return TenantBillingLookupResult.Unavailable();
        }

        return TenantBillingLookupResult.WithState(new TenantBillingState(
            responseTenantId,
            response.Slug,
            response.Name,
            operationalState,
            response.UsesBilling,
            response.MayAuthenticate,
            response.EvaluatedAtGmt6));
    }

    private static bool TryMapState(ProtoState protoState, out DomainState state)
    {
        switch (protoState)
        {
            case ProtoState.PendienteAdmin:
                state = DomainState.PENDIENTE_ADMIN;
                return true;
            case ProtoState.Activa:
                state = DomainState.ACTIVA;
                return true;
            case ProtoState.Suspendida:
                state = DomainState.SUSPENDIDA;
                return true;
            default:
                state = default;
                return false;
        }
    }
}
