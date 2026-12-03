using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.IdentityModel.Tokens;
using Saas.Billing.Application.UseCases.ChargeSheets;
using Saas.Billing.Application.UseCases.Cuts;
using Saas.Billing.Application.UseCases.Metrics;
using Saas.Billing.Application.UseCases.Payments;
using Saas.Billing.Domain.Common;

namespace Saas.Billing.IntegrationTests;

public sealed class ClinicMetricsIntegrationTests(MultiPostgresFixture fixture)
    : IClassFixture<MultiPostgresFixture>
{
    private static readonly Guid SpecA2Id = Guid.Parse("20000000-0000-0000-0000-000000000a09");
    private static readonly Guid EncA2Id = Guid.Parse("40000000-0000-0000-0000-000000000a02");
    private static readonly Guid EncA3Id = Guid.Parse("40000000-0000-0000-0000-000000000a03");

    private static string MintJwt(Guid sub, string role, Guid? tenantId)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(MultiPostgresFixture.JwtPrivateKeyPem);
        var credentials = new SigningCredentials(
            new RsaSecurityKey(rsa.ExportParameters(true)),
            SecurityAlgorithms.RsaSha256);

        var now = DateTime.UtcNow;
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, sub.ToString()),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new("role", role),
        };
        if (tenantId is Guid tid)
        {
            claims.Add(new Claim("tenant_id", tid.ToString()));
        }

        var token = new JwtSecurityToken(
            issuer: "saas-identity",
            audience: "vital-saas",
            claims: claims,
            notBefore: now.AddMinutes(-1),
            expires: now.AddMinutes(10),
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static async Task<T> SendAsync<T>(
        HttpClient client,
        HttpMethod method,
        string url,
        string token,
        object? payload = null)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (payload is not null)
        {
            req.Content = JsonContent.Create(payload);
        }

        var resp = await client.SendAsync(req);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            Assert.Fail($"Expected 2xx for {method} {url}, got {resp.StatusCode}: {errBody}");
        }

        var data = await resp.Content.ReadFromJsonAsync<T>();
        Assert.NotNull(data);
        return data;
    }

    [Fact]
    public async Task ClinicPaymentsAndCutsMetrics_ReturnSpecialistBreakdownPreparadoAmountIsolationAndOpenApi()
    {
        await using var factory = fixture.CreateFactory().WithWebHostBuilder(b =>
        {
            b.UseSetting("OpenApi:Enabled", "true");
            // Register a second specialist and two extra encounters in Clinic A
            b.UseSetting("Directory:Specialists:2:AccountId", SpecA2Id.ToString());
            b.UseSetting("Directory:Specialists:2:TenantId", MultiPostgresFixture.ClinicAId.ToString());
            b.UseSetting("Directory:Specialists:2:FullName", "Dr. Segundo Alfa");
            b.UseSetting("Directory:Specialists:2:Specialty", "Medicina General");
            b.UseSetting("Directory:Specialists:2:Active", "true");

            b.UseSetting("Clinical:Encounters:3:EncounterId", EncA2Id.ToString());
            b.UseSetting("Clinical:Encounters:3:TenantId", MultiPostgresFixture.ClinicAId.ToString());
            b.UseSetting("Clinical:Encounters:3:PatientId", MultiPostgresFixture.PatAId.ToString());
            b.UseSetting("Clinical:Encounters:3:RecordId", MultiPostgresFixture.RecAId.ToString());
            b.UseSetting("Clinical:Encounters:3:SpecialistId", MultiPostgresFixture.SpecAId.ToString());
            b.UseSetting("Clinical:Encounters:3:Status", "FINALIZADA");

            b.UseSetting("Clinical:Encounters:4:EncounterId", EncA3Id.ToString());
            b.UseSetting("Clinical:Encounters:4:TenantId", MultiPostgresFixture.ClinicAId.ToString());
            b.UseSetting("Clinical:Encounters:4:PatientId", MultiPostgresFixture.PatAId.ToString());
            b.UseSetting("Clinical:Encounters:4:RecordId", MultiPostgresFixture.RecAId.ToString());
            b.UseSetting("Clinical:Encounters:4:SpecialistId", SpecA2Id.ToString());
            b.UseSetting("Clinical:Encounters:4:Status", "FINALIZADA");
        });

        var client = factory.CreateDefaultClient();
        var adminAToken = MintJwt(MultiPostgresFixture.AdminAId, "ADMIN_CLINICA", MultiPostgresFixture.ClinicAId);
        var specAToken = MintJwt(MultiPostgresFixture.SpecAId, "ESPECIALISTA", MultiPostgresFixture.ClinicAId);
        var specA2Token = MintJwt(SpecA2Id, "ESPECIALISTA", MultiPostgresFixture.ClinicAId);
        var adminBToken = MintJwt(MultiPostgresFixture.AdminBId, "ADMIN_CLINICA", MultiPostgresFixture.ClinicBId);

        // Create 3 payments in Clinic A across 2 specialists and 3 methods
        async Task<PatientPaymentDto> PayAsync(Guid encId, decimal amount, string method)
        {
            var sheet = await SendAsync<ChargeSheetDto>(client, HttpMethod.Put, $"/v1/encounters/{encId}/charge-sheet", adminAToken, new
            {
                items = new[] { new { conceptCode = "CON", description = "Servicio", category = "CONSULTA", quantity = 1, unitPriceMxn = amount } },
            });
            await SendAsync<ChargeSheetDto>(client, HttpMethod.Post, $"/v1/charge-sheets/{sheet.Id}/review", adminAToken);
            return await SendAsync<PatientPaymentDto>(client, HttpMethod.Post, "/v1/payments", adminAToken, new
            {
                chargeSheetId = sheet.Id,
                amountMxn = amount,
                method,
            });
        }

        var pay1 = await PayAsync(MultiPostgresFixture.EncAId, 450.25m, "EFECTIVO");
        var pay2 = await PayAsync(EncA2Id, 1200.00m, "TARJETA");
        var pay3 = await PayAsync(EncA3Id, 650.50m, "TRANSFERENCIA");

        var todayGmt6 = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(-6)).DateTime).ToString("yyyy-MM-dd");

        // Create 3 cuts: PREPARADO (450.25), OBSERVADO (1200.00), CONFIRMADO (650.50)
        await SendAsync<SpecialistCutDetailDto>(client, HttpMethod.Post, "/v1/cuts", adminAToken, new
        {
            specialistId = MultiPostgresFixture.SpecAId,
            periodStartGmt6 = todayGmt6,
            periodEndGmt6 = todayGmt6,
            paymentIds = new[] { pay1.Id },
        });
        var cutObs = await SendAsync<SpecialistCutDetailDto>(client, HttpMethod.Post, "/v1/cuts", adminAToken, new
        {
            specialistId = MultiPostgresFixture.SpecAId,
            periodStartGmt6 = todayGmt6,
            periodEndGmt6 = todayGmt6,
            paymentIds = new[] { pay2.Id },
        });
        await SendAsync<SpecialistCutDetailDto>(client, HttpMethod.Post, $"/v1/cuts/{cutObs.Id}/observe", specAToken, new { note = "Revisar" });

        var cutConf = await SendAsync<SpecialistCutDetailDto>(client, HttpMethod.Post, "/v1/cuts", adminAToken, new
        {
            specialistId = SpecA2Id,
            periodStartGmt6 = todayGmt6,
            periodEndGmt6 = todayGmt6,
            paymentIds = new[] { pay3.Id },
        });
        await SendAsync<SpecialistCutDetailDto>(client, HttpMethod.Post, $"/v1/cuts/{cutConf.Id}/confirm", specA2Token, new { note = "OK" });

        // 1. Verify /v1/metrics/clinic/payments
        var payMetrics = await SendAsync<KpiEnvelopeDto<RecordedPaymentsKpiData>>(client, HttpMethod.Get, "/v1/metrics/clinic/payments", adminAToken);
        Assert.Equal("AVAILABLE", payMetrics.Status);
        Assert.NotNull(payMetrics.Data);
        Assert.Equal(2300.75m, payMetrics.Data.TotalMxn);
        Assert.Equal(3, payMetrics.Data.PaymentCount);
        Assert.Equal(2, payMetrics.Data.BySpecialist.Count);

        var spec1Dto = payMetrics.Data.BySpecialist.Single(s => s.SpecialistId == MultiPostgresFixture.SpecAId);
        var spec2Dto = payMetrics.Data.BySpecialist.Single(s => s.SpecialistId == SpecA2Id);
        Assert.Equal((2, 1650.25m), (spec1Dto.PaymentCount, spec1Dto.TotalMxn));
        Assert.Equal((1, 650.50m), (spec2Dto.PaymentCount, spec2Dto.TotalMxn));

        // 2. Verify /v1/metrics/clinic/cuts
        var cutMetrics = await SendAsync<KpiEnvelopeDto<CutsStatusKpiData>>(client, HttpMethod.Get, "/v1/metrics/clinic/cuts", adminAToken);
        Assert.Equal("AVAILABLE", cutMetrics.Status);
        Assert.NotNull(cutMetrics.Data);
        Assert.Equal(3, cutMetrics.Data.TotalCuts);
        Assert.Equal((1, 1, 1), (cutMetrics.Data.PreparadoCount, cutMetrics.Data.ObservadoCount, cutMetrics.Data.ConfirmadoCount));
        Assert.Equal(450.25m, cutMetrics.Data.PreparadoAmountMxn);
        Assert.Equal(1200.00m, cutMetrics.Data.ObservedAmountMxn);
        Assert.Equal(650.50m, cutMetrics.Data.ConfirmedAmountMxn);

        // 3. Clinic B isolated (0 payments and 0 cuts)
        var payMetricsB = await SendAsync<KpiEnvelopeDto<RecordedPaymentsKpiData>>(client, HttpMethod.Get, "/v1/metrics/clinic/payments", adminBToken);
        Assert.Equal(0m, payMetricsB.Data!.TotalMxn);
        Assert.Empty(payMetricsB.Data.BySpecialist);

        // 4. Non-Admin role -> 403
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/v1/metrics/clinic/payments"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", specAToken);
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // 5. OpenAPI schema check
        var openApi = await client.GetStringAsync("/openapi/v1.json");
        Assert.Contains("bySpecialist", openApi, StringComparison.Ordinal);
        Assert.Contains("preparadoAmountMxn", openApi, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClinicMetrics_NotApplicableAndPlatformUnavailable_BehaveAsContracted()
    {
        // 1. UsesBilling = false -> NOT_APPLICABLE
        await using (var factoryNotApp = fixture.CreateFactory().WithWebHostBuilder(b =>
            b.UseSetting("Platform:Tenants:0:UsesBilling", "false")))
        {
            var client = factoryNotApp.CreateDefaultClient();
            var adminAToken = MintJwt(MultiPostgresFixture.AdminAId, "ADMIN_CLINICA", MultiPostgresFixture.ClinicAId);
            var res = await SendAsync<KpiEnvelopeDto<RecordedPaymentsKpiData>>(client, HttpMethod.Get, "/v1/metrics/clinic/payments", adminAToken);
            Assert.Equal("NOT_APPLICABLE", res.Status);
            Assert.Null(res.Data);
        }

        // 2. Platform unavailable -> 503
        await using (var factory503 = fixture.CreateFactory().WithWebHostBuilder(b =>
            b.UseSetting("Platform:SimulateUnavailable", "true")))
        {
            var client = factory503.CreateDefaultClient();
            var adminAToken = MintJwt(MultiPostgresFixture.AdminAId, "ADMIN_CLINICA", MultiPostgresFixture.ClinicAId);
            using var req = new HttpRequestMessage(HttpMethod.Get, "/v1/metrics/clinic/cuts");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminAToken);
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        }
    }
}
