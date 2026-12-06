using System.Globalization;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Saas.Billing.Application.Ports;
using Saas.Billing.Domain.ValueObjects;
using Saas.Billing.Infrastructure.Security;
using Saas.Contracts.ClinicalEncounter.V1;

namespace Saas.Billing.Infrastructure.Clinical;

internal sealed class GrpcClinicalEncounterGatewayAdapter(
    InternalGrpcClient<Saas.Contracts.ClinicalAccess.V1.ClinicalAccessService.ClinicalAccessServiceClient> transport,
    ILogger<GrpcClinicalEncounterGatewayAdapter> logger) : IClinicalEncounterGatewayPort
{
    public async Task<EncounterLookupResult> GetEncounterAsync(Guid tenantId, Guid encounterId, CancellationToken cancellationToken = default)
    {
        var client = new ClinicalEncounterService.ClinicalEncounterServiceClient(transport.Channel);
        try
        {
            using var call = client.GetEncounterSummaryAsync(new GetEncounterSummaryRequest
            {
                TenantId = tenantId.ToString("D"),
                EncounterId = encounterId.ToString("D")
            }, transport.Call(cancellationToken));
            return Map(await call.ResponseAsync, tenantId, encounterId);
        }
        catch (RpcException ex) when (!cancellationToken.IsCancellationRequested && ex.StatusCode == StatusCode.NotFound)
        {
            return EncounterLookupResult.NotFound();
        }
        catch (RpcException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Clinical encounter summary failed with {StatusCode}.", ex.StatusCode);
            return EncounterLookupResult.Unavailable();
        }
    }

    private static EncounterLookupResult Map(GetEncounterSummaryResponse reply, Guid tenantId, Guid encounterId)
    {
        if (!ParseId(reply.TenantId, out var tenant) || tenant != tenantId ||
            !ParseId(reply.EncounterId, out var encounter) || encounter != encounterId ||
            !ParseId(reply.PatientId, out var patient) || !ParseId(reply.RecordId, out var record) ||
            !ParseId(reply.SpecialistId, out var specialist))
        {
            return EncounterLookupResult.Unavailable();
        }

        return reply.Status switch
        {
            EncounterSummaryStatus.EnCurso when reply.EndedAtUtc.Length == 0 =>
                EncounterLookupResult.WithEncounter(new(encounter, tenant, record, patient, specialist, EncounterStatus.EN_CURSO, null)),
            EncounterSummaryStatus.Finalizada when
                DateTimeOffset.TryParse(reply.EndedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) &&
                end.Offset == TimeSpan.Zero =>
                EncounterLookupResult.WithEncounter(new(encounter, tenant, record, patient, specialist, EncounterStatus.FINALIZADA, end)),
            _ => EncounterLookupResult.Unavailable()
        };
    }

    private static bool ParseId(string value, out Guid id) =>
        Guid.TryParseExact(value, "D", out id) && id != Guid.Empty;
}
