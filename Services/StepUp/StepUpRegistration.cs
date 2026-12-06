// SPDX-License-Identifier: UNLICENSED

using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AZOA.WebAPI.Services.StepUp;

/// <summary>Composition for device-signed step-up approvals; see Services/StepUp/AGENTS.md.</summary>
public static class StepUpRegistration
{
    /// <summary>
    /// Registers options, signature suites, stores, services, the money-operation guard and the webhook worker.
    /// Touches neither <c>IRealValueKycGate</c> nor the fiat/reversal chain, so the KYC-wrapper ordering rule in the root
    /// AGENTS.md is unaffected. Requires the OIDC provider registration (<c>IOidcSigningKeyService</c>) and the webhook
    /// transport (<c>WebhookSsrfGuard</c>, named HTTP client) already present in Program.cs.
    /// </summary>
    public static IServiceCollection AddStepUpApprovals(this IServiceCollection services, IConfiguration configuration)
    {
        // Security review R4a: the new-device delay and the onboarding exemption cannot be silently disabled outside dev/test.
        services.AddOptions<StepUpOptions>().Bind(configuration.GetSection(StepUpOptions.SectionName))
            .Validate<IHostEnvironment>((options, environment) => environment.IsDevelopment() || environment.IsEnvironment("Test")
                    || environment.IsEnvironment("IntegrationTest")
                    || (options.NewDeviceApprovalDelay >= TimeSpan.FromHours(1) && options.OnboardingWindow <= TimeSpan.FromHours(1)),
                "StepUp:NewDeviceApprovalDelay must be at least 1 hour and StepUp:OnboardingWindow at most 1 hour.")
            .ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStepUpSignatureSuite, Es256Suite>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStepUpSignatureSuite, MlDsa65Suite>());
        services.TryAddSingleton<ApprovalVerifier>();

        services.AddScoped<IStepUpDeviceStore, SurrealStepUpDeviceStore>();
        services.AddScoped<IStepUpEnrolmentTokenStore, SurrealStepUpEnrolmentTokenStore>();
        services.AddScoped<IStepUpApprovalStore, SurrealStepUpApprovalStore>();
        services.AddScoped<IStepUpWebhookStore, SurrealStepUpWebhookStore>();
        services.AddScoped<IStepUpOidcDirectory, StepUpOidcDirectory>();

        services.AddScoped<DeviceApprovalDelay>();
        services.AddScoped<IStepUpApprovalService, StepUpApprovalService>();
        services.AddScoped<IStepUpDeviceService, StepUpDeviceService>();
        services.AddScoped<IStepUpGuard, StepUpGuard>();

        services.AddHostedService<StepUpWebhookWorker>();
        return services;
    }
}
