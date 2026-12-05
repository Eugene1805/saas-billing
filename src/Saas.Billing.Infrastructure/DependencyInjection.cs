using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Saas.Billing.Application.Ports;
using Saas.Billing.Application.UseCases.Adjustments;
using Saas.Billing.Application.UseCases.ChargeSheets;
using Saas.Billing.Application.UseCases.Cuts;
using Saas.Billing.Application.UseCases.Metrics;
using Saas.Billing.Application.UseCases.Payments;
using Saas.Billing.Infrastructure.AccessControl;
using Saas.Billing.Infrastructure.Clinical;
using Saas.Billing.Infrastructure.Directory;
using Saas.Billing.Infrastructure.Persistence;
using Saas.Billing.Infrastructure.Persistence.Repositories;
using Saas.Billing.Infrastructure.Persistence.Tenancy;
using Saas.Billing.Infrastructure.Platform;
using Saas.Billing.Infrastructure.Security;
using Saas.Contracts.ClinicalAccess.V1;
using Saas.Contracts.IdentityDirectory.V1;
using Saas.Contracts.PlatformIdentity.V1;

namespace Saas.Billing.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddBillingInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration,
        bool isProduction = false)
    {
        var jwtSection = configuration.GetSection(JwtOptions.SectionName);
        if (!string.IsNullOrWhiteSpace(jwtSection["SigningKey"]))
        {
            throw new InvalidOperationException(
                "IDENTITY-SEC-01: La configuración heredada Jwt:SigningKey (HS256) ya no es admitida. Configura Jwt:PublicKeyPem o Jwt:PublicKeyPemPath.");
        }

        if (!string.IsNullOrWhiteSpace(jwtSection["PrivateKeyPem"]) ||
            !string.IsNullOrWhiteSpace(jwtSection["PrivateKeyPemPath"]))
        {
            throw new InvalidOperationException(
                "IDENTITY-SEC-01: saas-billing es un servicio consumidor y no debe recibir Jwt:PrivateKeyPem ni Jwt:PrivateKeyPemPath.");
        }

        services.Configure<JwtOptions>(jwtSection);
        var jwtOptions = jwtSection.Get<JwtOptions>() ?? new JwtOptions();
        services.AddSingleton(JwtPublicKeyMaterial.Create(jwtOptions));
        services.Configure<PlatformOptions>(configuration.GetSection(PlatformOptions.SectionName));
        var platformOptions = configuration.GetSection(PlatformOptions.SectionName).Get<PlatformOptions>() ?? new PlatformOptions();
        services.Configure<AccessControlOptions>(configuration.GetSection(AccessControlOptions.SectionName));
        services.Configure<ClinicalOptions>(configuration.GetSection(ClinicalOptions.SectionName));
        var directorySection = configuration.GetSection(DirectoryOptions.SectionName);
        services.Configure<DirectoryOptions>(directorySection);
        var directoryOptions = directorySection.Get<DirectoryOptions>() ?? new DirectoryOptions();
        var databasesSection = configuration.GetSection(TenantDatabasesOptions.SectionName);
        services.Configure<TenantDatabasesOptions>(databasesSection);
        if (isProduction)
        {
            services.AddOptions<TenantDatabasesOptions>()
                .Validate(options => options.RequireVerifyFull && options.EnforceDestinationPolicy &&
                    options.ExpectedDatabaseName == TenantDatabasesOptions.DefaultDatabaseName &&
                    options.ExpectedUsername == TenantDatabasesOptions.DefaultUsername,
                    "Production requires VerifyFull and the service-private PostgreSQL destination.")
                .ValidateOnStart();
        }

        services.AddSingleton<PostgreSqlTlsTrustResolver>();
        services.AddSingleton<ITenantConnectionResolver, TenantConnectionResolver>();
        services.AddSingleton<TenantDataSourcePool>();
        services.AddSingleton<ITenantBillingDbContextFactory, NpgsqlTenantBillingDbContextFactory>();
        services.AddSingleton<ITenantDatabaseMigratorPort, EfTenantDatabaseMigrator>();
        services.AddScoped<TenantBillingDbContextAccessor>();

        services.AddSingleton<IClockPort, SystemClockAdapter>();
        services.AddScoped<IChargeSheetRepository, EfChargeSheetRepository>();
        services.AddScoped<IPaymentRepository, EfPaymentRepository>();
        services.AddScoped<ISpecialistCutRepository, EfSpecialistCutRepository>();
        services.AddScoped<IBillingAdjustmentRepository, EfBillingAdjustmentRepository>();

        if (isProduction && !string.Equals(platformOptions.Mode, "Grpc", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "BI-D07-BILLING: En entorno Production, Platform:Mode debe ser 'Grpc' (prohibido fallback a catálogo local).");
        }

        if (string.Equals(platformOptions.Mode, "Grpc", StringComparison.OrdinalIgnoreCase))
        {
            var platformKey = platformOptions.ResolveInternalServiceKey();
            if (string.IsNullOrWhiteSpace(platformKey) ||
                Encoding.UTF8.GetByteCount(platformKey) < 32)
            {
                throw new InvalidOperationException(
                    "Platform:InternalServiceKey (o InternalServiceKeyFilePath) debe tener al menos 32 bytes UTF-8 cuando Platform:Mode=Grpc.");
            }

            services.AddSingleton(sp =>
            {
                var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("PlatformTenantAccessGrpcChannel");
                var channel = GrpcTlsChannelFactory.CreateChannel(
                    platformOptions.GrpcAddress,
                    platformOptions.ServerCaCertificatePath,
                    logger);
                return new TenantAccessService.TenantAccessServiceClient(channel);
            });
            services.AddScoped<ITenantBillingAccessPort, GrpcTenantBillingAccessAdapter>();
        }
        else
        {
            services.AddScoped<ITenantBillingAccessPort, LocalTenantBillingAccessAdapter>();
        }
        if (InternalGrpcClient<ClinicalAccessService.ClinicalAccessServiceClient>.IsIntegrated(configuration, "AccessControl", isProduction))
        {
            InternalGrpcClient<ClinicalAccessService.ClinicalAccessServiceClient>.Register(services, configuration, "AccessControl");
            services.AddScoped<IBillingAccessControlPort, GrpcBillingAccessControlAdapter>();
            services.AddScoped<IClinicalEncounterGatewayPort, GrpcClinicalEncounterGatewayAdapter>();
        }
        else
        {
            services.AddScoped<IBillingAccessControlPort, LocalBillingAccessControlAdapter>();
            services.AddScoped<IClinicalEncounterGatewayPort, LocalClinicalEncounterGatewayAdapter>();
        }

        if (InternalGrpcClient<IdentityDirectoryService.IdentityDirectoryServiceClient>.IsIntegrated(configuration, "Directory", isProduction))
        {
            var serviceKey = directoryOptions.ResolveInternalServiceKey();
            if (string.IsNullOrWhiteSpace(serviceKey) ||
                Encoding.UTF8.GetByteCount(serviceKey) < 32)
            {
                throw new InvalidOperationException(
                    "Directory:InternalServiceKey (o InternalServiceKeyFilePath) debe tener al menos 32 bytes UTF-8 cuando Directory:Mode=Grpc.");
            }

            services.AddSingleton(sp =>
            {
                var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("IdentityDirectoryGrpcChannel");
                var channel = GrpcTlsChannelFactory.CreateChannel(
                    directoryOptions.GrpcAddress,
                    directoryOptions.ServerCaCertificatePath,
                    logger);
                return new IdentityDirectoryService.IdentityDirectoryServiceClient(channel);
            });
            services.AddScoped<IBillingDirectoryPort, GrpcBillingDirectoryAdapter>();
        }
        else
        {
            services.AddScoped<IBillingDirectoryPort, LocalBillingDirectoryAdapter>();
        }
        services.AddScoped<BillingDbInitializer>();

        services.AddScoped<ListChargeSheetsUseCase>();
        services.AddScoped<GetChargeSheetByIdUseCase>();
        services.AddScoped<UpsertChargeSheetUseCase>();
        services.AddScoped<ReviewChargeSheetUseCase>();
        services.AddScoped<ReopenChargeSheetUseCase>();

        services.AddScoped<ListPaymentsUseCase>();
        services.AddScoped<RecordFullPaymentUseCase>();

        services.AddScoped<ListCutsUseCase>();
        services.AddScoped<GetCutByIdUseCase>();
        services.AddScoped<PrepareCutUseCase>();
        services.AddScoped<ReviseCutUseCase>();
        services.AddScoped<ConfirmCutUseCase>();
        services.AddScoped<ObserveCutUseCase>();

        services.AddScoped<ListAdjustmentsUseCase>();
        services.AddScoped<CreateAdjustmentUseCase>();

        services.AddScoped<GetClinicPaymentsMetricUseCase>();
        services.AddScoped<GetClinicCutsMetricUseCase>();

        return services;
    }
}
