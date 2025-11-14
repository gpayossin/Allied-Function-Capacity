using AlliedFunc.Infrastructure.PowerBiEmbedded;
using AlliedFunc.Infrastructure.Storage;
using AlliedFunc.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var host = new HostBuilder()
    .ConfigureFunctionsWorkerDefaults()
    .ConfigureServices((ctx, services) =>
    {
        services.AddHttpClient();

        services.AddSingleton<ICapacityTimerRepository, CapacityTimerRepository>();
        services.AddSingleton<IPowerBiCapacityClient, PowerBiCapacityClient>();
        services.AddSingleton<ICapacityActionLogger, CapacityActionLogger>();
    })
    .Build();

await host.RunAsync();
