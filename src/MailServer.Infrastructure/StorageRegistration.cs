using MailServer.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace MailServer.Infrastructure;

internal static class StorageRegistration
{
    public static IServiceCollection AddMessageStorage(this IServiceCollection services)
    {
        services.AddSingleton<FileMessageContentStore>();
        services.AddSingleton<IMessageContentStore>(provider => provider.GetRequiredService<FileMessageContentStore>());
        services.AddSingleton<IMessageStorageMaintenance>(provider => provider.GetRequiredService<FileMessageContentStore>());
        return services;
    }
}
