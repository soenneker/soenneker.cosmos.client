using System;
using System.Text.Json.Serialization;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Soenneker.Utils.MemoryStream.Abstract;
using Soenneker.Utils.HttpClientCache.Abstract;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Soenneker.Cosmos.Client.Abstract;
using Soenneker.Utils.HttpClientCache.Registrar;
using Soenneker.Utils.MemoryStream.Registrars;

namespace Soenneker.Cosmos.Client.Registrars;

/// <summary>
/// A utility library for Azure Cosmos client accessibility
/// </summary>
public static class CosmosClientUtilRegistrar
{
    /// <summary>
    /// Registers Cosmos Client Util with a singleton lifetime.
    /// </summary>
    /// <param name="services">Service collection that receives the registration.</param>
    /// <returns>The same service collection, so additional registrations can be chained.</returns>
    [RequiresUnreferencedCode("Reflection serialization requires preserved document members. Supply a generated JsonSerializerContext instead.")]
    [RequiresDynamicCode("Reflection serialization can require runtime code generation. Supply a generated JsonSerializerContext instead.")]
    public static IServiceCollection AddCosmosClientUtilAsSingleton(this IServiceCollection services)
    {
        return Register(services, static sp => new CosmosClientUtil(
            sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<IMemoryStreamUtil>(),
            sp.GetRequiredService<ILogger<CosmosClientUtil>>(), sp.GetRequiredService<IHttpClientCache>()));
    }

    /// <summary>Registers the Cosmos client with source-generated serialization metadata.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="jsonContext">Metadata for all documents and query projections used by the client.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddCosmosClientUtilAsSingleton(this IServiceCollection services, JsonSerializerContext jsonContext)
    {
        ArgumentNullException.ThrowIfNull(jsonContext);
        return Register(services, sp => new CosmosClientUtil(
            sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<IMemoryStreamUtil>(),
            sp.GetRequiredService<ILogger<CosmosClientUtil>>(), sp.GetRequiredService<IHttpClientCache>(), jsonContext));
    }

    private static IServiceCollection Register(IServiceCollection services, Func<IServiceProvider, ICosmosClientUtil> factory)
    {
        services.AddHttpClientCacheAsSingleton()
                .AddMemoryStreamUtilAsSingleton()
                .TryAddSingleton(factory);

        return services;
    }
}
