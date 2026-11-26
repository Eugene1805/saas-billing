using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Saas.Billing.Application.UseCases.Adjustments;
using Saas.Billing.Application.UseCases.ChargeSheets;
using Saas.Billing.Application.UseCases.Cuts;
using Saas.Billing.Application.UseCases.Metrics;
using Saas.Billing.Application.UseCases.Payments;
using Saas.Billing.Domain.Common;

namespace Saas.Billing.IntegrationTests;

public sealed class MultiTenantIsolationIntegrationTests(MultiPostgresFixture fixture)
    : IClassFixture<MultiPostgresFixture>
{
    [Fact]
    public async Task BillingOperations_AndCutFlow_ArePhysicallyIsolatedAcrossTenantPostgresInstances()
    {
        await using var factory = fixture.CreateFactory();
        var client = factory.CreateDefaultClient();

        var adminAToken = SignJwt(MultiPostgresFixture.AdminAId, MultiPostgresFixture.ClinicAId, "ADMIN_CLINICA", "Admin Alfa", "admin@alfa.demo");
        var specAToken = SignJwt(MultiPostgresFixture.SpecAId, MultiPostgresFixture.ClinicAId, "ESPECIALISTA", "Dra. Alfa", "dra@alfa.demo");
        var adminBToken = SignJwt(MultiPostgresFixture.AdminBId, MultiPostgresFixture.ClinicBId, "ADMIN_CLINICA", "Admin Beta", "admin@beta.demo");

        // 1. Clínica Alfa: crear hoja ABIERTA -> REVISADA -> cobro completo -> corte -> confirmar -> ajuste vinculado
        var sheetA = await SendAsync<ChargeSheetDto>(
            client,
            HttpMethod.Put,
            $"/v1/encounters/{MultiPostgresFixture.EncAId}/charge-sheet",
            adminAToken,
            new
            {
                items = new[]
                {
                    new { conceptCode = "CON-ESP", description = "Consulta de especialidad", category = "CONSULTA", quantity = 1, unitPriceMxn = 1200m },
                    new { conceptCode = "EST-ECG", description = "Electrocardiograma", category = "ESTUDIO", quantity = 1, unitPriceMxn = 650m },
                },
            });
        Assert.Equal("ABIERTA", sheetA.Status);
        Assert.Equal(1850m, sheetA.TotalMxn);

        var reviewedA = await SendAsync<ChargeSheetDto>(
            client,
            HttpMethod.Post,
            $"/v1/charge-sheets/{sheetA.Id}/review",
            adminAToken);
        Assert.Equal("REVISADA", reviewedA.Status);

        var paymentA = await SendAsync<PatientPaymentDto>(
            client,
            HttpMethod.Post,
            "/v1/payments",
            adminAToken,
            new { chargeSheetId = sheetA.Id, amountMxn = 1850m, method = "TARJETA" });
        Assert.StartsWith("COB-", paymentA.Folio);

        var todayGmt6 = Gmt6Clock.FormatDateGmt6(Gmt6Clock.ToDateOnlyGmt6(DateTimeOffset.UtcNow));
        var cutA = await SendAsync<SpecialistCutDetailDto>(
            client,
            HttpMethod.Post,
            "/v1/cuts",
            adminAToken,
            new
            {
                specialistId = MultiPostgresFixture.SpecAId,
                periodStartGmt6 = todayGmt6,
                periodEndGmt6 = todayGmt6,
                paymentIds = new[] { paymentA.Id },
            });
        Assert.Equal("PREPARADO", cutA.Status);
        Assert.Equal(1850m, cutA.TotalMxn);

        var confirmedCutA = await SendAsync<SpecialistCutDetailDto>(
            client,
            HttpMethod.Post,
            $"/v1/cuts/{cutA.Id}/confirm",
            specAToken,
            new { note = "Conforme" });
        Assert.Equal("CONFIRMADO", confirmedCutA.Status);

        var adjustmentA = await SendAsync<BillingAdjustmentDto>(
            client,
            HttpMethod.Post,
            "/v1/adjustments",
            adminAToken,
            new { targetType = "CUT", targetId = cutA.Id, deltaMxn = -150m, reason = "Bonificación clínica alfa" });
        Assert.StartsWith("AJU-", adjustmentA.Folio);

        // 2. Clínica Beta opera en su propia instancia PostgreSQL 17
        var sheetB = await SendAsync<ChargeSheetDto>(
            client,
            HttpMethod.Put,
            $"/v1/encounters/{MultiPostgresFixture.EncBId}/charge-sheet",
            adminBToken,
            new
            {
                items = new[]
                {
                    new { conceptCode = "CON-GEN", description = "Consulta general Beta", category = "CONSULTA", quantity = 1, unitPriceMxn = 900m },
                },
            });
        await SendAsync<ChargeSheetDto>(
            client,
            HttpMethod.Post,
            $"/v1/charge-sheets/{sheetB.Id}/review",
            adminBToken);
        var paymentB = await SendAsync<PatientPaymentDto>(
            client,
            HttpMethod.Post,
            "/v1/payments",
            adminBToken,
            new { chargeSheetId = sheetB.Id, amountMxn = 900m, method = "EFECTIVO" });
        Assert.Equal("COB-", paymentB.Folio[..4]);

        // 3. Aislamiento lógico HTTP: Beta no puede ver hojas de Alfa ni métricas de Alfa
        using (var crossReq = new HttpRequestMessage(HttpMethod.Get, $"/v1/charge-sheets/{sheetA.Id}"))
        {
            crossReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminBToken);
            var crossResp = await client.SendAsync(crossReq);
            Assert.Equal(HttpStatusCode.NotFound, crossResp.StatusCode);
        }

        var listB = await SendAsync<ChargeSheetListResponse>(client, HttpMethod.Get, "/v1/charge-sheets", adminBToken);
        Assert.Single(listB.Items);
        Assert.Equal(sheetB.Id, listB.Items[0].Id);

        var metricsA = await SendAsync<KpiEnvelopeDto<RecordedPaymentsKpiData>>(client, HttpMethod.Get, "/v1/metrics/clinic/payments", adminAToken);
        var metricsB = await SendAsync<KpiEnvelopeDto<RecordedPaymentsKpiData>>(client, HttpMethod.Get, "/v1/metrics/clinic/payments", adminBToken);
        Assert.Equal("AVAILABLE", metricsA.Status);
        Assert.Equal(1850m, metricsA.Data?.TotalMxn);
        Assert.Equal("AVAILABLE", metricsB.Status);
        Assert.Equal(900m, metricsB.Data?.TotalMxn);

        // 4. Verificación SQL directa por instancia PostgreSQL
        Assert.Equal(1L, await CountSqlAsync(fixture.TenantADbConnectionString, "SELECT COUNT(*) FROM billing.charge_sheets;"));
        Assert.Equal(1L, await CountSqlAsync(fixture.TenantADbConnectionString, "SELECT COUNT(*) FROM billing.patient_payments;"));
        Assert.Equal(1L, await CountSqlAsync(fixture.TenantADbConnectionString, "SELECT COUNT(*) FROM billing.specialist_cuts;"));
        Assert.Equal(1L, await CountSqlAsync(fixture.TenantADbConnectionString, "SELECT COUNT(*) FROM billing.billing_adjustments;"));
        Assert.Equal(0L, await CountSqlAsync(fixture.TenantADbConnectionString, $"SELECT COUNT(*) FROM billing.charge_sheets WHERE tenant_id <> '{MultiPostgresFixture.ClinicAId}';"));

        Assert.Equal(1L, await CountSqlAsync(fixture.TenantBDbConnectionString, "SELECT COUNT(*) FROM billing.charge_sheets;"));
        Assert.Equal(1L, await CountSqlAsync(fixture.TenantBDbConnectionString, "SELECT COUNT(*) FROM billing.patient_payments;"));
        Assert.Equal(0L, await CountSqlAsync(fixture.TenantBDbConnectionString, "SELECT COUNT(*) FROM billing.specialist_cuts;"));
        Assert.Equal(0L, await CountSqlAsync(fixture.TenantBDbConnectionString, "SELECT COUNT(*) FROM billing.billing_adjustments;"));
        Assert.Equal(0L, await CountSqlAsync(fixture.TenantBDbConnectionString, $"SELECT COUNT(*) FROM billing.charge_sheets WHERE tenant_id <> '{MultiPostgresFixture.ClinicBId}';"));
    }

    [Fact]
    public async Task UnconfiguredTenantDatabase_FailsClosedWith503()
    {
        await using var factory = fixture.CreateFactory();
        var client = factory.CreateDefaultClient();

        var unconfiguredToken = SignJwt(
            MultiPostgresFixture.AdminUnconfiguredId,
            MultiPostgresFixture.ClinicUnconfiguredId,
            "ADMIN_CLINICA",
            "Admin Sin BD",
            "admin@sinbd.demo");

        using var req = new HttpRequestMessage(HttpMethod.Get, "/v1/charge-sheets");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", unconfiguredToken);
        var resp = await client.SendAsync(req);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        using var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Equal("TENANT_DATABASE_NOT_CONFIGURED", json.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task JwtRs256Validation_EnforcesIdentitySec01Contract()
    {
        await using var factory = fixture.CreateFactory();
        var client = factory.CreateDefaultClient();
        var validToken = SignJwt(
            MultiPostgresFixture.AdminAId,
            MultiPostgresFixture.ClinicAId,
            "ADMIN_CLINICA",
            "Admin Alfa",
            "admin@alfa.demo");

        // 1. HS256 (alg confusion con clave pública) rechazado con 401.
        var algConfusion = SignHs256(MultiPostgresFixture.AdminAId, MultiPostgresFixture.ClinicAId, "ADMIN_CLINICA", MultiPostgresFixture.JwtPublicKeyPem);
        Assert.Equal(HttpStatusCode.Unauthorized, await GetStatusAsync(client, "/v1/charge-sheets", algConfusion));

        // 2. alg: none rechazado con 401.
        var parts = validToken.Split('.');
        var noneHeader = Base64UrlEncoder.Encode("""{"alg":"none","typ":"JWT"}""");
        Assert.Equal(HttpStatusCode.Unauthorized, await GetStatusAsync(client, "/v1/charge-sheets", $"{noneHeader}.{parts[1]}."));

        // 3. Otra clave RSA-2048 rechazada con 401.
        using var otherRsa = System.Security.Cryptography.RSA.Create(2048);
        var otherKeyToken = SignJwt(
            MultiPostgresFixture.AdminAId,
            MultiPostgresFixture.ClinicAId,
            "ADMIN_CLINICA",
            "Admin Alfa",
            "admin@alfa.demo",
            customPrivatePem: otherRsa.ExportPkcs8PrivateKeyPem());
        Assert.Equal(HttpStatusCode.Unauthorized, await GetStatusAsync(client, "/v1/charge-sheets", otherKeyToken));

        // 4. Token RS256 expirado rechazado con 401.
        var expiredToken = SignJwt(
            MultiPostgresFixture.AdminAId,
            MultiPostgresFixture.ClinicAId,
            "ADMIN_CLINICA",
            "Admin Alfa",
            "admin@alfa.demo",
            issuedAtUtc: DateTime.UtcNow.AddMinutes(-20));
        Assert.Equal(HttpStatusCode.Unauthorized, await GetStatusAsync(client, "/v1/charge-sheets", expiredToken));

        // 5. SUPER_ADMIN con tenant_id rechazado con 401.
        var superWithTenant = SignJwt(
            Guid.Parse("20000000-0000-0000-0000-000000000001"),
            MultiPostgresFixture.ClinicAId,
            "SUPER_ADMIN",
            "Operador SaaS",
            "super@vital.demo");
        Assert.Equal(HttpStatusCode.Unauthorized, await GetStatusAsync(client, "/v1/charge-sheets", superWithTenant));

        // 6. Rol clínico sin tenant_id rechazado con 401.
        var clinicWithoutTenant = SignJwt(
            MultiPostgresFixture.AdminAId,
            null,
            "ADMIN_CLINICA",
            "Admin Alfa",
            "admin@alfa.demo");
        Assert.Equal(HttpStatusCode.Unauthorized, await GetStatusAsync(client, "/v1/charge-sheets", clinicWithoutTenant));
    }

    private static string SignJwt(
        Guid accountId,
        Guid? tenantId,
        string role,
        string fullName,
        string email,
        string? customPrivatePem = null,
        DateTime? issuedAtUtc = null)
    {
        using var rsa = System.Security.Cryptography.RSA.Create();
        rsa.ImportFromPem(customPrivatePem ?? MultiPostgresFixture.JwtPrivateKeyPem);
        var creds = new SigningCredentials(
            new RsaSecurityKey(rsa.ExportParameters(true)),
            SecurityAlgorithms.RsaSha256);
        var now = issuedAtUtc ?? DateTime.UtcNow;
        var claims = new List<Claim>
        {
            new("sub", accountId.ToString()),
            new("role", role),
            new("full_name", fullName),
            new("email", email),
        };
        if (tenantId is Guid tid)
        {
            claims.Add(new Claim("tenant_id", tid.ToString()));
        }

        var token = new JwtSecurityToken(
            issuer: "saas-identity",
            audience: "vital-saas",
            claims: claims,
            notBefore: now.AddSeconds(-5),
            expires: now.AddMinutes(15),
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static string SignHs256(Guid accountId, Guid? tenantId, string role, string secret)
    {
        var creds = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)), SecurityAlgorithms.HmacSha256);
        var now = DateTime.UtcNow;
        var claims = new List<Claim> { new("sub", accountId.ToString()), new("role", role) };
        if (tenantId is Guid tid)
        {
            claims.Add(new Claim("tenant_id", tid.ToString()));
        }

        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: "saas-identity",
            audience: "vital-saas",
            claims: claims,
            notBefore: now.AddSeconds(-5),
            expires: now.AddMinutes(15),
            signingCredentials: creds));
    }

    private static async Task<HttpStatusCode> GetStatusAsync(HttpClient client, string url, string bearerToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        var resp = await client.SendAsync(req);
        return resp.StatusCode;
    }

    private static async Task<T> SendAsync<T>(
        HttpClient client,
        HttpMethod method,
        string url,
        string bearerToken,
        object? payload = null)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        if (payload is not null)
        {
            req.Content = JsonContent.Create(payload);
        }

        var resp = await client.SendAsync(req);
        var raw = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, $"{method} {url} failed with {(int)resp.StatusCode}: {raw}");
        var parsed = JsonSerializer.Deserialize<T>(raw, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(parsed);
        return parsed!;
    }

    private static async Task<long> CountSqlAsync(string connectionString, string sql)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var scalar = await cmd.ExecuteScalarAsync();
        return Convert.ToInt64(scalar);
    }
}
