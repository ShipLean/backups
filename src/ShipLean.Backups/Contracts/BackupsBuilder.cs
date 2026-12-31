using Microsoft.Extensions.DependencyInjection;

namespace ShipLean.Backups;

// The Use methods are in Registration.
public sealed partial class BackupsBuilder(IServiceCollection services, BackupsOptions options)
{
    public IServiceCollection Services => services;
    public BackupsOptions Options => options;
}
