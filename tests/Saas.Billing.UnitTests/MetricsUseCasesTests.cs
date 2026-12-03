using Saas.Billing.Application.UseCases.Metrics;
using Saas.Billing.Domain.Entities;
using Saas.Billing.Domain.ValueObjects;

namespace Saas.Billing.UnitTests;

public sealed class MetricsUseCasesTests
{
    private static readonly Guid NorteTenantId = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid SurTenantId = Guid.Parse("10000000-0000-0000-0000-000000000004");

    [Fact]
    public async Task ClinicMetrics_DistinguishesAvailableZeroAndNotApplicable()
    {
        var clock = new FakeClockPort(new DateTimeOffset(2026, 11, 22, 16, 0, 0, TimeSpan.Zero));
        var tenantPort = new FakeTenantBillingPort();
        tenantPort.Tenants[NorteTenantId] = new TenantBillingState(
            NorteTenantId, "clinica-norte", "Clínica Norte", TenantOperationalState.ACTIVA, true, true, "2026-11-22T10:00:00-06:00");
        tenantPort.Tenants[SurTenantId] = new TenantBillingState(
            SurTenantId, "clinica-sur", "Clínica Sur", TenantOperationalState.ACTIVA, false, true, "2026-11-22T10:00:00-06:00");

        var paymentRepo = new InMemoryPaymentRepository();
        var cutRepo = new InMemoryCutRepository();

        var p1 = PatientPayment.Create(
            Guid.NewGuid(),
            "COB-2026-0001",
            NorteTenantId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            1850m,
            PaymentMethod.TARJETA,
            new DateTimeOffset(2026, 11, 14, 18, 40, 0, TimeSpan.Zero),
            Guid.NewGuid(),
            "Enf. Clara");
        paymentRepo.Items.Add(p1);

        var cut = SpecialistCut.Create(
            Guid.NewGuid(),
            "CORTE-2026-0001",
            NorteTenantId,
            p1.SpecialistId,
            "Dra. Mendoza",
            new DateOnly(2026, 11, 1),
            new DateOnly(2026, 11, 15),
            [p1],
            Guid.NewGuid(),
            "Enf. Clara",
            clock.UtcNow);
        cutRepo.Items.Add(cut);

        var payMetric = new GetClinicPaymentsMetricUseCase(tenantPort, paymentRepo, clock);
        var cutMetric = new GetClinicCutsMetricUseCase(tenantPort, cutRepo, clock);

        var adminNorte = new BillingActorContext(Guid.NewGuid(), NorteTenantId, OrgRole.ADMIN_CLINICA, "Admin Norte");
        var adminSur = new BillingActorContext(Guid.NewGuid(), SurTenantId, OrgRole.ADMIN_CLINICA, "Admin Sur");
        var superAdmin = new BillingActorContext(Guid.NewGuid(), null, OrgRole.SUPER_ADMIN, "SuperAdmin");

        var forbidden = await payMetric.ExecuteAsync(superAdmin, null, null);
        Assert.Equal("FORBIDDEN_METRICS_ROLE", forbidden.Error.Code);

        var nortePay = await payMetric.ExecuteAsync(adminNorte, "2026-11-01", "2026-11-30");
        Assert.Equal("AVAILABLE", nortePay.Value.Status);
        Assert.Equal(1850m, nortePay.Value.Data!.TotalMxn);
        Assert.Equal(1850m, nortePay.Value.Data.ByMethod.TARJETA);
        Assert.Single(nortePay.Value.Data.BySpecialist);
        Assert.Equal(p1.SpecialistId, nortePay.Value.Data.BySpecialist[0].SpecialistId);

        var emptyZero = await payMetric.ExecuteAsync(adminNorte, "2025-01-01", "2025-01-31");
        Assert.Equal("AVAILABLE", emptyZero.Value.Status);
        Assert.Equal(0m, emptyZero.Value.Data!.TotalMxn);
        Assert.Empty(emptyZero.Value.Data.BySpecialist);
        Assert.Equal(0m, emptyZero.Value.Data!.TotalMxn);
        Assert.Equal(0, emptyZero.Value.Data.PaymentCount);

        var norteCuts = await cutMetric.ExecuteAsync(adminNorte, "2026-11-01", "2026-11-30");
        Assert.Equal("AVAILABLE", norteCuts.Value.Status);
        Assert.Equal(1, norteCuts.Value.Data!.TotalCuts);
        Assert.Equal(1, norteCuts.Value.Data.PreparadoCount);

        var surPay = await payMetric.ExecuteAsync(adminSur, null, null);
        Assert.Equal("NOT_APPLICABLE", surPay.Value.Status);
        Assert.Null(surPay.Value.Data);

        var surCuts = await cutMetric.ExecuteAsync(adminSur, null, null);
        Assert.Equal("NOT_APPLICABLE", surCuts.Value.Status);
        Assert.Null(surCuts.Value.Data);
    }

    [Fact]
    public async Task PaymentsAndCutsMetrics_AggregateBySpecialistMethodsThreeCutStatesAndHandleUnavailablePlatform()
    {
        var clock = new FakeClockPort(new DateTimeOffset(2026, 11, 22, 16, 0, 0, TimeSpan.Zero));
        var tenantPort = new FakeTenantBillingPort();
        tenantPort.Tenants[NorteTenantId] = new TenantBillingState(
            NorteTenantId, "clinica-norte", "Clínica Norte", TenantOperationalState.ACTIVA, true, true, "2026-11-22T10:00:00-06:00");

        var spec1 = Guid.Parse("20000000-0000-0000-0000-000000000011");
        var spec2 = Guid.Parse("20000000-0000-0000-0000-000000000022");
        var paymentRepo = new InMemoryPaymentRepository();
        var cutRepo = new InMemoryCutRepository();

        var p1 = PatientPayment.Create(Guid.NewGuid(), "COB-1", NorteTenantId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), spec1,
            450.25m, PaymentMethod.EFECTIVO, DateTimeOffset.Parse("2026-11-10T10:00:00-06:00").ToUniversalTime(), Guid.NewGuid(), "Aux");
        var p2 = PatientPayment.Create(Guid.NewGuid(), "COB-2", NorteTenantId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), spec1,
            1200.00m, PaymentMethod.TARJETA, DateTimeOffset.Parse("2026-11-11T10:00:00-06:00").ToUniversalTime(), Guid.NewGuid(), "Aux");
        var p3 = PatientPayment.Create(Guid.NewGuid(), "COB-3", NorteTenantId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), spec2,
            650.50m, PaymentMethod.TRANSFERENCIA, DateTimeOffset.Parse("2026-11-12T10:00:00-06:00").ToUniversalTime(), Guid.NewGuid(), "Aux");
        paymentRepo.Items.AddRange([p1, p2, p3]);

        var cutPrep = SpecialistCut.Create(Guid.NewGuid(), "C-1", NorteTenantId, spec1, "Spec 1",
            new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 15), [p1], Guid.NewGuid(), "Aux", clock.UtcNow);
        var cutObs = SpecialistCut.Create(Guid.NewGuid(), "C-2", NorteTenantId, spec1, "Spec 1",
            new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 15), [p2], Guid.NewGuid(), "Aux", clock.UtcNow);
        cutObs.MarkObserved("Spec 1", "Revisar", clock.UtcNow);
        var cutConf = SpecialistCut.Create(Guid.NewGuid(), "C-3", NorteTenantId, spec2, "Spec 2",
            new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 15), [p3], Guid.NewGuid(), "Aux", clock.UtcNow);
        cutConf.MarkConfirmed("Spec 2", "OK", clock.UtcNow);
        cutRepo.Items.AddRange([cutPrep, cutObs, cutConf]);

        var adminNorte = new BillingActorContext(Guid.NewGuid(), NorteTenantId, OrgRole.ADMIN_CLINICA, "Admin Norte");
        var payUseCase = new GetClinicPaymentsMetricUseCase(tenantPort, paymentRepo, clock);
        var cutUseCase = new GetClinicCutsMetricUseCase(tenantPort, cutRepo, clock);

        var payResult = await payUseCase.ExecuteAsync(adminNorte, "2026-11-01", "2026-11-30");
        Assert.True(payResult.IsSuccess);
        Assert.NotNull(payResult.Value.Data);
        Assert.Equal(2300.75m, payResult.Value.Data.TotalMxn);
        Assert.Equal(3, payResult.Value.Data.PaymentCount);
        Assert.Equal(2, payResult.Value.Data.BySpecialist.Count);

        var s1 = payResult.Value.Data.BySpecialist.Single(s => s.SpecialistId == spec1);
        var s2 = payResult.Value.Data.BySpecialist.Single(s => s.SpecialistId == spec2);
        Assert.Equal((2, 1650.25m), (s1.PaymentCount, s1.TotalMxn));
        Assert.Equal((450.25m, 1200.00m, 0m), (s1.ByMethod.EFECTIVO, s1.ByMethod.TARJETA, s1.ByMethod.TRANSFERENCIA));
        Assert.Equal((1, 650.50m), (s2.PaymentCount, s2.TotalMxn));
        Assert.Equal((0m, 0m, 650.50m), (s2.ByMethod.EFECTIVO, s2.ByMethod.TARJETA, s2.ByMethod.TRANSFERENCIA));

        var cutResult = await cutUseCase.ExecuteAsync(adminNorte, "2026-11-10", "2026-11-20");
        Assert.True(cutResult.IsSuccess);
        Assert.NotNull(cutResult.Value.Data);
        Assert.Equal(3, cutResult.Value.Data.TotalCuts);
        Assert.Equal((1, 1, 1), (cutResult.Value.Data.PreparadoCount, cutResult.Value.Data.ObservadoCount, cutResult.Value.Data.ConfirmadoCount));
        Assert.Equal(450.25m, cutResult.Value.Data.PreparadoAmountMxn);
        Assert.Equal(1200.00m, cutResult.Value.Data.ObservedAmountMxn);
        Assert.Equal(650.50m, cutResult.Value.Data.ConfirmedAmountMxn);

        // Authoritative source unavailable -> 503 PLATFORM_UNAVAILABLE
        tenantPort.Unavailable = true;
        var unavailable = await payUseCase.ExecuteAsync(adminNorte, null, null);
        Assert.False(unavailable.IsSuccess);
        Assert.Equal(503, unavailable.Error.HttpStatus);
        Assert.Equal("PLATFORM_UNAVAILABLE", unavailable.Error.Code);
    }
}
