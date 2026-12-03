using Saas.Billing.Application.Ports;
using Saas.Billing.Domain.Common;
using Saas.Billing.Domain.ValueObjects;

namespace Saas.Billing.Application.UseCases.Metrics;

public sealed class GetClinicPaymentsMetricUseCase(
    ITenantBillingAccessPort tenantPort,
    IPaymentRepository paymentRepository,
    IClockPort clock)
{
    public async Task<Result<KpiEnvelopeDto<RecordedPaymentsKpiData>>> ExecuteAsync(
        BillingActorContext actor,
        string? fromDateGmt6,
        string? toDateGmt6,
        CancellationToken cancellationToken = default)
    {
        var guard = MetricsGuardHelper.ValidateActorAndDateRange(actor, fromDateGmt6, toDateGmt6);
        if (!guard.IsSuccess)
        {
            return Result<KpiEnvelopeDto<RecordedPaymentsKpiData>>.Failure(guard.Error);
        }

        var tenantCheck = await BillingUseCaseGuards.CheckTenantStateAsync(actor, tenantPort, cancellationToken);
        if (!tenantCheck.IsSuccess)
        {
            return Result<KpiEnvelopeDto<RecordedPaymentsKpiData>>.Failure(tenantCheck.Error);
        }

        var (fromDate, toDate) = guard.Value;
        var evaluatedAtGmt6 = Gmt6Clock.FormatIsoGmt6(clock.UtcNow);
        var fromLabel = fromDate is DateOnly f ? Gmt6Clock.FormatDateGmt6(f) : null;
        var toLabel = toDate is DateOnly t ? Gmt6Clock.FormatDateGmt6(t) : null;

        if (!tenantCheck.Value.UsesBilling)
        {
            return Result<KpiEnvelopeDto<RecordedPaymentsKpiData>>.Success(
                new KpiEnvelopeDto<RecordedPaymentsKpiData>(
                    "RECORDED_PAYMENTS",
                    "NOT_APPLICABLE",
                    null,
                    evaluatedAtGmt6,
                    fromLabel,
                    toLabel,
                    "Esta clínica no tiene Billing habilitado (CU-16 A2)."));
        }

        var fromUtc = fromDate is DateOnly fd ? Gmt6Clock.ToUtcDayBounds(fd, fd).StartUtc : (DateTimeOffset?)null;
        var toExclusiveUtc = toDate is DateOnly td ? Gmt6Clock.ToUtcDayBounds(td, td).EndExclusiveUtc : (DateTimeOffset?)null;

        var aggregates = await paymentRepository.AggregateForMetricsAsync(
            tenantCheck.Value.TenantId,
            fromUtc,
            toExclusiveUtc,
            cancellationToken);

        var bySpecialist = aggregates
            .GroupBy(a => a.SpecialistId)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var specEfectivo = MoneyHelper.RoundMxn(g.Where(x => x.Method == PaymentMethod.EFECTIVO).Sum(x => x.TotalMxn));
                var specTarjeta = MoneyHelper.RoundMxn(g.Where(x => x.Method == PaymentMethod.TARJETA).Sum(x => x.TotalMxn));
                var specTransferencia = MoneyHelper.RoundMxn(g.Where(x => x.Method == PaymentMethod.TRANSFERENCIA).Sum(x => x.TotalMxn));
                var specTotal = MoneyHelper.RoundMxn(specEfectivo + specTarjeta + specTransferencia);
                var specCount = g.Sum(x => x.PaymentCount);

                return new SpecialistPaymentMetricsDto(
                    g.Key,
                    specCount,
                    specTotal,
                    new PaymentMethodBreakdownDto(specEfectivo, specTarjeta, specTransferencia));
            })
            .ToList();

        var efectivo = MoneyHelper.RoundMxn(bySpecialist.Sum(s => s.ByMethod.EFECTIVO));
        var tarjeta = MoneyHelper.RoundMxn(bySpecialist.Sum(s => s.ByMethod.TARJETA));
        var transferencia = MoneyHelper.RoundMxn(bySpecialist.Sum(s => s.ByMethod.TRANSFERENCIA));
        var totalMxn = MoneyHelper.RoundMxn(efectivo + tarjeta + transferencia);
        var paymentCount = bySpecialist.Sum(s => s.PaymentCount);

        var data = new RecordedPaymentsKpiData(
            totalMxn,
            paymentCount,
            new PaymentMethodBreakdownDto(efectivo, tarjeta, transferencia),
            bySpecialist);

        return Result<KpiEnvelopeDto<RecordedPaymentsKpiData>>.Success(
            new KpiEnvelopeDto<RecordedPaymentsKpiData>(
                "RECORDED_PAYMENTS",
                "AVAILABLE",
                data,
                evaluatedAtGmt6,
                fromLabel,
                toLabel,
                null));
    }
}
