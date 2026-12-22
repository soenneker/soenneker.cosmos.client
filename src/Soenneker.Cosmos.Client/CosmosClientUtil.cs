using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Soenneker.Atomics.ValueBools;
using Soenneker.Cosmos.Client.Abstract;
using Soenneker.Cosmos.Serializer;
using Soenneker.Dtos.HttpClientOptions;
using Soenneker.Enums.DeployEnvironment;
using Soenneker.Extensions.Configuration;
using Soenneker.Extensions.String;
using Soenneker.Extensions.ValueTask;
using Soenneker.Hashing.Sha256;
using Soenneker.Utils.HttpClientCache.Abstract;
using Soenneker.Utils.MemoryStream.Abstract;
using Soenneker.Dictionaries.Singletons;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Security;
using System.Text;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Cosmos.Client;

public sealed class CosmosClientUtil : ICosmosClientUtil
{
    private static readonly Action<ILogger, string, Exception?> _logInitializing =
        LoggerMessage.Define<string>(LogLevel.Information, default,
            "Initializing Cosmos client using endpoint: {endpoint}");

    private static readonly Action<ILogger, string, Exception?> _logInitialized =
        LoggerMessage.Define<string>(LogLevel.Information, default,
            "Finished initializing Cosmos client using endpoint: {endpoint}");

    private static readonly Action<ILogger, int, Exception?> _logTimeout =
        LoggerMessage.Define<int>(LogLevel.Debug, default,
            "Setting timeout for Cosmos to {timeout}s");

    private static readonly Sha256HashingUtil _sha256 = new();

    private readonly ILogger<CosmosClientUtil> _logger;
    private readonly IHttpClientCache _httpClientCache;
    private readonly string _endpoint;
    private readonly string _accountKey;
    private readonly string _defaultClientKey;
    private static readonly ConditionalWeakTable<string, ConditionalWeakTable<string, string>> _clientKeys = new();

    private readonly SingletonDictionary<CosmosClient, string, string> _clients;

    private readonly bool _allowBulkExecution;
    private readonly bool _allowInsecureServerCertificate;
    private readonly ConnectionMode _connectionMode;
    private readonly string _httpCachePrefix = $"cosmos:{Guid.NewGuid():N}";
    private readonly ConcurrentDictionary<string, byte> _httpCacheKeys = new(StringComparer.Ordinal);

    private ValueAtomicBool _disposed = new(false);

    private readonly CosmosSystemTextJsonSerializer _serializer;

    private static readonly TimeSpan _pooledLifetime = TimeSpan.FromMinutes(10);

    [RequiresUnreferencedCode("Reflection serialization requires preserved document members. Supply a generated JsonSerializerContext instead.")]
    [RequiresDynamicCode("Reflection serialization can require runtime code generation. Supply a generated JsonSerializerContext instead.")]
    public CosmosClientUtil(IConfiguration config, IMemoryStreamUtil memoryStreamUtil, ILogger<CosmosClientUtil> logger,
        IHttpClientCache httpClientCache)
        : this(config, logger, httpClientCache, new CosmosSystemTextJsonSerializer(memoryStreamUtil))
    {
    }

    public CosmosClientUtil(IConfiguration config, IMemoryStreamUtil memoryStreamUtil, ILogger<CosmosClientUtil> logger,
        IHttpClientCache httpClientCache, JsonSerializerContext jsonContext)
        : this(config, logger, httpClientCache, new CosmosSystemTextJsonSerializer(memoryStreamUtil, jsonContext))
    {
    }

    private CosmosClientUtil(IConfiguration config, ILogger<CosmosClientUtil> logger, IHttpClientCache httpClientCache,
        CosmosSystemTextJsonSerializer serializer)
    {
        _logger = logger;
        _httpClientCache = httpClientCache;

        var environment = config.GetStringStrict("Environment");
        _allowBulkExecution = config.GetValue<bool>("Azure:Cosmos:AllowBulkExecution");
        var connectionMode = config.GetValue<string>("Azure:Cosmos:ConnectionMode");

        _connectionMode = string.IsNullOrEmpty(connectionMode) ? ConnectionMode.Direct :
            connectionMode.EqualsIgnoreCase("Direct") ? ConnectionMode.Direct :
            connectionMode.EqualsIgnoreCase("Gateway") ? ConnectionMode.Gateway :
            throw new InvalidOperationException("Invalid Azure Cosmos connection mode specified");

        bool isTestEnvironment = environment == DeployEnvironment.Local.Name || environment == DeployEnvironment.Test.Name;
        _allowInsecureServerCertificate = config.GetValue<bool>("Azure:Cosmos:AllowInsecureServerCertificate");

        if (_allowInsecureServerCertificate && !isTestEnvironment)
            throw new InvalidOperationException("Insecure Cosmos server certificates can only be enabled in Local or Test environments.");

        _endpoint = config.GetStringStrict("Azure:Cosmos:Endpoint");
        _accountKey = config.GetStringStrict("Azure:Cosmos:AccountKey");
        _defaultClientKey = CreateClientKey(_endpoint, _accountKey);

        _serializer = serializer;

        _clients = new SingletonDictionary<CosmosClient, string, string>(InitializeClient);

    }

    private async ValueTask<CosmosClient> InitializeClient(string key, string endpoint, string accountKey,
        CancellationToken cancellationToken)
    {
        _logInitializing(_logger, endpoint, null);

        string httpKey = $"{_httpCachePrefix}:{endpoint}";
        _httpCacheKeys.TryAdd(httpKey, 0);

        HttpClient httpClient = await GetHttpClient(httpKey, cancellationToken).NoSync();

        var clientOptions = new CosmosClientOptions
        {
            ConnectionMode = _connectionMode,
            AllowBulkExecution = _allowBulkExecution,
            Serializer = _serializer,
            HttpClientFactory = () => httpClient
        };

        var client = new CosmosClient(endpoint, accountKey, clientOptions);

        _logInitialized(_logger, endpoint, null);

        return client;
    }

    private ValueTask<HttpClient> GetHttpClient(string key, CancellationToken cancellationToken)
    {
        // No closure: state passed explicitly + static lambda
        return _httpClientCache.Get(key,
            (allowInsecureServerCertificate: _allowInsecureServerCertificate, logger: _logger, pooledLifetime: _pooledLifetime), static state =>
            {
                HttpClientOptions httpClientOptions;

                if (state.allowInsecureServerCertificate)
                {
                    state.logger.LogWarning("Dangerously accepting any server certificate for Cosmos!");

                    const int timeoutSecs = 120;

                    if (state.logger.IsEnabled(LogLevel.Debug))
                        _logTimeout(state.logger, timeoutSecs, null);

                    httpClientOptions = new HttpClientOptions
                    {
                        Timeout = TimeSpan.FromSeconds(timeoutSecs),
                        PooledConnectionLifetime = state.pooledLifetime,
                        ModifyPrimaryHandler = static handler => handler.SslOptions = new SslClientAuthenticationOptions
                        {
                            RemoteCertificateValidationCallback = static (_, _, _, _) => true
                        }
                    };
                }
                else
                {
                    httpClientOptions = new HttpClientOptions
                    {
                        PooledConnectionLifetime = state.pooledLifetime
                    };
                }

                return httpClientOptions;
            }, cancellationToken);
    }

    public ValueTask<CosmosClient> Get(CancellationToken cancellationToken = default)
    {
        return _clients.Get(_defaultClientKey, _endpoint, _accountKey, cancellationToken);
    }

    public ValueTask<CosmosClient> Get(string endpoint, string accountKey,
        CancellationToken cancellationToken = default)
    {
        return _clients.Get(GetClientKey(endpoint, accountKey), endpoint, accountKey, cancellationToken);
    }

    private string GetClientKey(string endpoint, string accountKey) =>
        endpoint == _endpoint && accountKey == _accountKey ? _defaultClientKey : CreateClientKey(endpoint, accountKey);

    private static string CreateClientKey(string endpoint, string accountKey)
    {
        // Weak identity keys keep rotating credentials out of the cache once callers release them.
        return _clientKeys.GetValue(accountKey, static _ => new ConditionalWeakTable<string, string>())
                          .GetOrAdd(endpoint, static (url, key) => string.Concat(url, "|", GetAccountKeyHash(key)), accountKey);
    }

    private static string GetAccountKeyHash(string accountKey)
    {
        int byteCount = Encoding.UTF8.GetByteCount(accountKey);
        byte[]? rented = null;
        Span<byte> utf8 = byteCount <= 256 ? stackalloc byte[byteCount] : (rented = ArrayPool<byte>.Shared.Rent(byteCount)).AsSpan(0, byteCount);
        try
        {
            Encoding.UTF8.GetBytes(accountKey, utf8);
            Span<byte> hash = stackalloc byte[32];
            _sha256.TryHash(utf8, hash, out _);
            return Convert.ToHexString(hash);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_disposed.TrySetTrue())
            return;

        await _clients.DisposeAsync().NoSync();

        foreach (var entry in _httpCacheKeys)
            await _httpClientCache.Remove(entry.Key).NoSync();
    }

    public void Dispose()
    {
        if (!_disposed.TrySetTrue())
            return;

        _clients.Dispose();

        foreach (var entry in _httpCacheKeys)
            _httpClientCache.RemoveSync(entry.Key);
    }
}
