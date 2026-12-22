using Microsoft.Extensions.DependencyInjection.Extensions;
using CodeControl.Application.Dashboards;
using CodeControl.Application.History;
using CodeControl.Core.Abstractions;
using CodeControl.Infrastructure.Export;
using CodeControl.Infrastructure.Paths;
using CodeControl.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;

namespace CodeControl.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, AppPaths paths, int passwordIterations = Pbkdf2PasswordHasher.DefaultIterations)
    {
        services.AddSingleton(paths);
        services.AddSingleton<IPasswordHasher>(new Pbkdf2PasswordHasher(passwordIterations));
        services.AddSingleton<ISecretProtector>(new SecretProtector(paths.Config));
        services.AddSingleton<IHistoryTableWriterFactory, HistoryTableWriterFactory>();
        services.AddSingleton<IDashboardImageStore, DashboardImageStore>();
        services.AddSingleton(sp => new Licensing.LicenseOptions { DevelopmentMode = Licensing.LicenseOptions.DevelopmentFromEnvironment() });
        services.AddSingleton<Licensing.LicenseService>();
        services.TryAddSingleton<Core.Licensing.ILicenseProvider>(sp => sp.GetRequiredService<Licensing.LicenseService>());
        return services;
    }
}
