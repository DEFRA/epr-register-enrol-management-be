using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolManagementBe.Test.TestSupport;

/// <summary>
/// RA-941: the documents a database holds once a test app's startup work has
/// run, so a test class that shares one app (and so one database) across its
/// tests can give every test the database a fresh app would:
/// <see cref="RestoreAsync"/> empties every collection and puts the captured
/// documents back. Collections and indexes are kept, so a restore costs a few
/// milliseconds where an app per test costs most of a second.
/// </summary>
public sealed class DatabaseSnapshot
{
    private readonly IMongoDatabase _database;
    private readonly Dictionary<string, List<BsonDocument>> _documents;

    private DatabaseSnapshot(IMongoDatabase database, Dictionary<string, List<BsonDocument>> documents)
    {
        _database = database;
        _documents = documents;
    }

    public static async Task<DatabaseSnapshot> CaptureAsync(IMongoDatabase database)
    {
        var documents = new Dictionary<string, List<BsonDocument>>(StringComparer.Ordinal);
        foreach (var name in await CollectionNamesAsync(database))
        {
            documents[name] = await database
                .GetCollection<BsonDocument>(name)
                .Find(FilterDefinition<BsonDocument>.Empty)
                .ToListAsync();
        }

        return new DatabaseSnapshot(database, documents);
    }

    /// <summary>Puts the database back to the captured documents, including collections created since.</summary>
    public async Task RestoreAsync()
    {
        foreach (var name in await CollectionNamesAsync(_database))
        {
            var collection = _database.GetCollection<BsonDocument>(name);
            await collection.DeleteManyAsync(FilterDefinition<BsonDocument>.Empty);
            if (_documents.TryGetValue(name, out var documents) && documents.Count > 0)
            {
                await collection.InsertManyAsync(documents.Select(d => d.DeepClone().AsBsonDocument));
            }
        }
    }

    private static async Task<List<string>> CollectionNamesAsync(IMongoDatabase database)
    {
        var names = await database.ListCollectionNamesAsync(
            new ListCollectionNamesOptions { Filter = new BsonDocument("type", "collection") }
        );
        return (await names.ToListAsync())
            .Where(n => !n.StartsWith("system.", StringComparison.Ordinal))
            .ToList();
    }
}
