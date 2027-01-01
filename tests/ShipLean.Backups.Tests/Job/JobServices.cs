using Microsoft.Extensions.DependencyInjection;

namespace ShipLean.Backups.Tests.Job;

internal static class JobServices
{
    // Validates that everything registered can be built, as a host does.
    public static ServiceProvider BuildServiceProviderForTests(this IServiceCollection services) =>
        (ServiceProvider)new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateScopes = true }).CreateServiceProvider(services);
}
