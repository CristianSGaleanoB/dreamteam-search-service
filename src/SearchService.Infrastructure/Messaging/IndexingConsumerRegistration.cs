using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace SearchService.Infrastructure.Messaging;

public static class IndexingConsumerRegistration
{
    public static IServiceCollection AddIndexingConsumer(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<IndexingConsumerOptions>, IndexingConsumerOptionsValidator>();
        services.AddOptions<IndexingConsumerOptions>().Bind(configuration.GetSection(IndexingConsumerOptions.Section)).ValidateOnStart();
        if (configuration.GetValue<bool>($"{IndexingConsumerOptions.Section}:Enabled"))
        {
            services.AddSingleton<IIndexingStream, ValkeyIndexingStream>();
            services.AddHostedService<IndexingConsumer>();
        }
        return services;
    }
}
