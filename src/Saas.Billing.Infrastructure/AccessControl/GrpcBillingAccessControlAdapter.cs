using Grpc.Core;
using Microsoft.Extensions.Logging;
using Saas.Billing.Application.Ports;
using Saas.Billing.Domain.ValueObjects;
using Saas.Billing.Infrastructure.Security;
using Saas.Contracts.ClinicalAccess.V1;

namespace Saas.Billing.Infrastructure.AccessControl;

internal sealed class GrpcBillingAccessControlAdapter(
    InternalGrpcClient<ClinicalAccessService.ClinicalAccessServiceClient> transport,
    ILogger<GrpcBillingAccessControlAdapter> logger) : IBillingAccessControlPort
{
    public async Task<AccessControlCheckResult> EvaluatePatientAccessAsync(
        Guid actorAccountId, Guid tenantId, OrgRole actorRole, Guid patientId,
        BillingAccessOperation operation, CancellationToken cancellationToken = default)
    {
        var capability = operation switch
        {
            BillingAccessOperation.READ_PATIENT_BILLING => ClinicalAccessCapability.BillingReadPatientBilling,
            BillingAccessOperation.MANAGE_BILLING => ClinicalAccessCapability.BillingManageBilling,
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

        var client = new ClinicalAccessService.ClinicalAccessServiceClient(transport.Channel);
        try
        {
            using var call = client.EvaluatePatientAccessAsync(new EvaluatePatientAccessRequest
            {
                TenantId = tenantId.ToString("D"),
                ActorAccountId = actorAccountId.ToString("D"),
                ClaimedRole = actorRole.ToString(),
                PatientId = patientId.ToString("D"),
                Capability = capability
            }, transport.Call(cancellationToken));
            var reply = await call.ResponseAsync;
            return reply.Outcome switch
            {
                AccessEvaluationOutcome.Allowed when Guid.TryParseExact(reply.ResolvedRecordId, "D", out var resolved) &&
                    resolved != Guid.Empty && ValidBasis(actorRole, reply.AccessBasis) =>
                    AccessControlCheckResult.Allow(),
                AccessEvaluationOutcome.Denied => Denied(),
                AccessEvaluationOutcome.PatientNotFound => AccessControlCheckResult.MissingPatient(),
                _ => AccessControlCheckResult.Unavailable()
            };
        }
        catch (RpcException ex) when (!cancellationToken.IsCancellationRequested && ex.StatusCode == StatusCode.PermissionDenied)
        {
            return Denied();
        }
        catch (RpcException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Clinical access evaluation failed with {StatusCode}.", ex.StatusCode);
            return AccessControlCheckResult.Unavailable();
        }
    }

    public async Task<AuthorizedPatientsScopeResult> GetAuthorizedPatientIdsAsync(
        Guid actorAccountId, Guid tenantId, OrgRole actorRole, CancellationToken cancellationToken = default)
    {
        var client = new ClinicalAccessService.ClinicalAccessServiceClient(transport.Channel);
        try
        {
            using var call = client.GetAuthorizedPatientScopeAsync(new GetAuthorizedPatientScopeRequest
            {
                TenantId = tenantId.ToString("D"),
                ActorAccountId = actorAccountId.ToString("D"),
                ClaimedRole = actorRole.ToString(),
                Capability = ClinicalAccessCapability.BillingReadPatientBilling
            }, transport.Call(cancellationToken));
            return MapScope(actorRole, await call.ResponseAsync);
        }
        catch (RpcException ex) when (!cancellationToken.IsCancellationRequested && ex.StatusCode == StatusCode.PermissionDenied)
        {
            return AuthorizedPatientsScopeResult.Denied();
        }
        catch (RpcException ex) when (!cancellationToken.IsCancellationRequested && ex.StatusCode == StatusCode.ResourceExhausted)
        {
            return AuthorizedPatientsScopeResult.LimitExceeded();
        }
        catch (RpcException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Clinical access scope failed with {StatusCode}.", ex.StatusCode);
            return AuthorizedPatientsScopeResult.Unavailable();
        }
    }

    private static AuthorizedPatientsScopeResult MapScope(OrgRole role, GetAuthorizedPatientScopeResponse reply)
    {
        var ids = new HashSet<Guid>();
        if (reply.MaxScopeLimit <= 0 || reply.AllowedPatientIds.Count > reply.MaxScopeLimit)
        {
            return AuthorizedPatientsScopeResult.Unavailable();
        }

        foreach (var raw in reply.AllowedPatientIds)
        {
            if (!Guid.TryParseExact(raw, "D", out var id) || id == Guid.Empty || !ids.Add(id))
            {
                return AuthorizedPatientsScopeResult.Unavailable();
            }
        }

        return reply.ScopeKind switch
        {
            AuthorizedScopeKind.AllTenantPatients when role == OrgRole.ADMIN_CLINICA && ids.Count == 0 =>
                AuthorizedPatientsScopeResult.All(),
            AuthorizedScopeKind.RestrictedPatientSet when ids.Count > 0 => AuthorizedPatientsScopeResult.Restricted(ids),
            AuthorizedScopeKind.Empty when ids.Count == 0 => AuthorizedPatientsScopeResult.Restricted(ids),
            _ => AuthorizedPatientsScopeResult.Unavailable()
        };
    }

    private static AccessControlCheckResult Denied() =>
        AccessControlCheckResult.Denied("FORBIDDEN_CLINICAL_ACCESS", "El actor no tiene acceso clínico vigente.");

    private static bool ValidBasis(OrgRole role, AccessBasis basis) => role switch
    {
        OrgRole.ADMIN_CLINICA => basis == AccessBasis.AdminClinicaAdministrative,
        OrgRole.AUXILIAR => basis == AccessBasis.AuxiliarLinkedSpecialist,
        _ => false
    };
}
