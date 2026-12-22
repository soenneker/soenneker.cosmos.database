using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Soenneker.Cosmos.Client.Abstract;
using Soenneker.Cosmos.Database.Abstract;
using Soenneker.Cosmos.Database.Setup.Abstract;
using Soenneker.Cosmos.Database.Utils;
using Soenneker.Dictionaries.SingletonKeys;
using Soenneker.Extensions.Configuration;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Hashing.Sha256;
using System;
using System.Text;
using System.Runtime.CompilerServices;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Cosmos.Database;

public sealed class CosmosDatabaseUtil : ICosmosDatabaseUtil
{
    private static readonly Action<ILogger, string, Exception?> _logDatabaseError =
        LoggerMessage.Define<string>(LogLevel.Error, default,
            "{message}");

    private static readonly Action<ILogger, string, string, Exception?> _logDeletingDatabase =
        LoggerMessage.Define<string, string>(LogLevel.Critical, default,
            "Deleting database {database} from endpoint {endpoint}! ...");

    private static readonly Action<ILogger, string, string, Exception?> _logDeletedDatabase =
        LoggerMessage.Define<string, string>(LogLevel.Warning, default,
            "Finished deleting database {database} from endpoint {endpoint}");

    private static readonly ConditionalWeakTable<string, string> _accountKeyHashes = new();
    private static readonly Sha256HashingUtil _sha256 = new();

    private readonly ILogger<CosmosDatabaseUtil> _logger;

    private readonly SingletonKeyDictionary<CosmosDatabaseKey, Microsoft.Azure.Cosmos.Database, CosmosDatabaseArgs> _databases;

    private readonly ICosmosClientUtil _cosmosClientUtil;
    private readonly ICosmosDatabaseSetupUtil _cosmosDatabaseSetupUtil;
    private readonly bool _ensureDatabaseOnFirstUse;

    private readonly DefaultCosmosConfig _default;
    private readonly string _defaultAccountKeyHash;

    public CosmosDatabaseUtil(ICosmosClientUtil cosmosClientUtil, ICosmosDatabaseSetupUtil cosmosDatabaseSetupUtil, IConfiguration config,
        ILogger<CosmosDatabaseUtil> logger)
    {
        _logger = logger;
        _cosmosClientUtil = cosmosClientUtil;
        _cosmosDatabaseSetupUtil = cosmosDatabaseSetupUtil;

        _ensureDatabaseOnFirstUse = config.GetValue("Azure:Cosmos:EnsureDatabaseOnFirstUse", true);

        _default = new DefaultCosmosConfig(Endpoint: config.GetStringStrict("Azure:Cosmos:Endpoint"),
            AccountKey: config.GetStringStrict("Azure:Cosmos:AccountKey"), DatabaseName: config.GetStringStrict("Azure:Cosmos:DatabaseName"));

        _defaultAccountKeyHash = GetAccountKeyHash(_default.AccountKey);
        _databases = new SingletonKeyDictionary<CosmosDatabaseKey, Microsoft.Azure.Cosmos.Database, CosmosDatabaseArgs>(CreateDatabase);
    }

    private async ValueTask<Microsoft.Azure.Cosmos.Database> CreateDatabase(CosmosDatabaseKey _, CosmosDatabaseArgs args, CancellationToken token)
    {
        CosmosClient client = await _cosmosClientUtil.Get(args.Endpoint, args.AccountKey, token)
                                                     .NoSync();

        try
        {
            if (_ensureDatabaseOnFirstUse)
            {
                await _cosmosDatabaseSetupUtil.Ensure(args.Endpoint, args.AccountKey, args.DatabaseName, token)
                                              .NoSync();
            }

            return client.GetDatabase(args.DatabaseName);
        }
        catch (Exception e)
        {
            string message = $"*** CosmosDatabaseUtil *** Failed to get database for endpoint {args.Endpoint ?? "unknown"}. " +
                             "This probably means we were unable to connect to Cosmos. We'll try to connect again next request.";

            _logDatabaseError(_logger, message, e);
            throw new InvalidOperationException(message, e);
        }
    }

    public ValueTask<Microsoft.Azure.Cosmos.Database> Get(CancellationToken cancellationToken = default) =>
        Get(_default.Endpoint, _default.AccountKey, _default.DatabaseName, cancellationToken);

    public ValueTask<Microsoft.Azure.Cosmos.Database> Get(string endpoint, string accountKey, string databaseName,
        CancellationToken cancellationToken = default)
    {
        CosmosDatabaseKey key = GetKey(endpoint, accountKey, databaseName);
        var args = new CosmosDatabaseArgs(endpoint, accountKey, databaseName);

        return _databases.Get(key, args, cancellationToken);
    }

    public ValueTask Delete(CancellationToken cancellationToken = default) =>
        Delete(_default.Endpoint, _default.AccountKey, _default.DatabaseName, cancellationToken);

    public async ValueTask Delete(string endpoint, string accountKey, string databaseName, CancellationToken cancellationToken = default)
    {
        _logDeletingDatabase(_logger, databaseName, endpoint, null);

        Microsoft.Azure.Cosmos.Database database = await Get(endpoint, accountKey, databaseName, cancellationToken)
            .NoSync();

        await database.DeleteAsync(cancellationToken: cancellationToken)
                      .NoSync();

        CosmosDatabaseKey key = GetKey(endpoint, accountKey, databaseName);

        await _databases.Remove(key, cancellationToken)
                        .NoSync();

        _logDeletedDatabase(_logger, databaseName, endpoint, null);
    }

    private CosmosDatabaseKey GetKey(string endpoint, string accountKey, string databaseName)
    {
        return new CosmosDatabaseKey(endpoint, databaseName)
        {
            AccountKeyHash = accountKey == _default.AccountKey ? _defaultAccountKeyHash : _accountKeyHashes.GetValue(accountKey, GetAccountKeyHash)
        };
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

    public ValueTask DisposeAsync() => _databases.DisposeAsync();

    public void Dispose() => _databases.Dispose();
}
