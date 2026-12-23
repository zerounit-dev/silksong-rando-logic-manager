using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Silksong_Rando_Logic_Manager.Services.HttpLogging;

// Owned exclusively by the hosted writer. No domain context or migration, ATTACH,
// account lookup, repair, retention, or retry of an uncertain envelope.
internal sealed class HttpLogStore : IDisposable
{
    private readonly SqliteConnection connection;

    private const string Requests = """
        CREATE TABLE HttpRequests (
            Id INTEGER PRIMARY KEY,
            RequestId TEXT NOT NULL,
            StartedUtc TEXT NOT NULL,
            FinishedUtc TEXT NOT NULL,
            Method TEXT NOT NULL,
            Path TEXT NOT NULL,
            QueryString TEXT NOT NULL,
            AuthenticationState TEXT NOT NULL CHECK
                (AuthenticationState IN ('unobserved','anonymous','account','bypass')),
            AccountId TEXT NULL,
            ObservedStatusCode INTEGER NULL CHECK
                (ObservedStatusCode IS NULL OR ObservedStatusCode BETWEEN 100 AND 599),
            Outcome TEXT NOT NULL CHECK (Outcome IN ('completed','incomplete')),
            TotalElapsedMs REAL NOT NULL CHECK (TotalElapsedMs >= 0),
            ResponseStartElapsedMs REAL NULL CHECK
                (ResponseStartElapsedMs IS NULL OR
                 ResponseStartElapsedMs BETWEEN 0 AND TotalElapsedMs),
            ResponseCompletionElapsedMs REAL NULL CHECK
                (ResponseCompletionElapsedMs IS NULL OR ResponseCompletionElapsedMs >= 0),
            CHECK ((AuthenticationState = 'account' AND AccountId IS NOT NULL) OR
                   (AuthenticationState <> 'account' AND AccountId IS NULL)),
            CHECK (ResponseCompletionElapsedMs IS NULL OR
                   (Outcome = 'completed' AND ResponseStartElapsedMs IS NOT NULL)),
            CHECK (Outcome <> 'completed' OR ObservedStatusCode IS NOT NULL)
        )
        """;
    private const string Exceptions = """
        CREATE TABLE HttpExceptions (
            Id INTEGER PRIMARY KEY,
            HttpRequestId INTEGER NOT NULL REFERENCES HttpRequests(Id),
            OccurredUtc TEXT NOT NULL,
            Ordinal INTEGER NOT NULL CHECK (Ordinal >= 1),
            ExceptionType TEXT NOT NULL,
            Message TEXT NOT NULL,
            ExceptionText TEXT NOT NULL,
            UNIQUE (HttpRequestId, Ordinal)
        )
        """;
    private const string ServerExceptions = """
        CREATE TABLE ServerExceptions (
            Id INTEGER PRIMARY KEY,
            OccurredUtc TEXT NOT NULL,
            Category TEXT NOT NULL,
            LogLevel TEXT NOT NULL CHECK
                (LogLevel IN ('Trace','Debug','Information','Warning','Error','Critical')),
            EventId INTEGER NOT NULL,
            EventName TEXT NULL,
            LogMessage TEXT NOT NULL,
            ExceptionType TEXT NOT NULL,
            ExceptionMessage TEXT NOT NULL,
            ExceptionText TEXT NOT NULL,
            RequestId TEXT NULL
        )
        """;
    private static readonly (string Type, string Name, string Table, string? Sql)[] HttpSchema =
    [
        ("table", "HttpRequests", "HttpRequests", Requests),
        ("index", "IX_HttpRequests_StartedUtc", "HttpRequests", "CREATE INDEX IX_HttpRequests_StartedUtc ON HttpRequests(StartedUtc)"),
        ("index", "IX_HttpRequests_RequestId", "HttpRequests", "CREATE INDEX IX_HttpRequests_RequestId ON HttpRequests(RequestId)"),
        ("table", "HttpExceptions", "HttpExceptions", Exceptions),
        ("index", "sqlite_autoindex_HttpExceptions_1", "HttpExceptions", null)
    ];
    private static readonly (string Type, string Name, string Table, string? Sql)[] ServerSchema =
    [
        ("table", "ServerExceptions", "ServerExceptions", ServerExceptions),
        ("index", "IX_ServerExceptions_OccurredUtc", "ServerExceptions", "CREATE INDEX IX_ServerExceptions_OccurredUtc ON ServerExceptions(OccurredUtc)")
    ];
    private static readonly (string Type, string Name, string Table, string? Sql)[] Schema = [.. HttpSchema, .. ServerSchema];

    internal HttpLogStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false,
            ForeignKeys = true, DefaultTimeout = 1
        }.ToString());
        try
        {
            connection.Open();
            var journal = Scalar("PRAGMA journal_mode;")?.ToString();
            if (!string.Equals(journal, "delete", StringComparison.OrdinalIgnoreCase))
            {
                // Switching a persistent SQLite journal mode can change the file.
                // Reject unknown/unhealthy stores before even attempting that switch.
                // SQLite cannot switch out of WAL inside the schema transaction.
                using (var inspection = connection.BeginTransaction(deferred: true))
                {
                    ClassifySchema(inspection);
                    inspection.Commit();
                }
                journal = Scalar("PRAGMA journal_mode=DELETE;")?.ToString();
            }
            if (!string.Equals(journal, "delete", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Logging journal mode unavailable.");
            Execute("PRAGMA synchronous=FULL;");
            if (Convert.ToInt64(Scalar("PRAGMA foreign_keys;"), CultureInfo.InvariantCulture) != 1 ||
                Convert.ToInt64(Scalar("PRAGMA synchronous;"), CultureInfo.InvariantCulture) != 2)
                throw new InvalidOperationException("Logging connection policy unavailable.");
            // Native recovery is left to SQLite. Validate health and inventory again
            // after any journal switch, in the same transaction that can write DDL.
            using var transaction = connection.BeginTransaction();
            var missing = ClassifySchema(transaction);
            if (missing.Length != 0)
            {
                foreach (var item in missing)
                    if (item.Sql is not null) Execute(item.Sql, transaction);
                if (!MatchesSchema(ReadSchema(transaction), Schema))
                    throw new InvalidOperationException("Incompatible logging schema.");
                ValidateForeignKeys(transaction);
            }
            transaction.Commit();
        }
        catch { connection.Dispose(); throw; }
    }

    private List<(string Type, string Name, string Table, string? Sql)> ReadSchema(SqliteTransaction transaction)
    {
        using var command = Command("SELECT type,name,tbl_name,sql FROM sqlite_schema;", transaction);
        using var reader = command.ExecuteReader();
        var rows = new List<(string, string, string, string?)>();
        while (reader.Read()) rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        return rows;
    }

    private (string Type, string Name, string Table, string? Sql)[] ClassifySchema(SqliteTransaction transaction)
    {
        var actual = ReadSchema(transaction);
        var legacy = false;
        (string Type, string Name, string Table, string? Sql)[] missing;
        if (actual.Count == 0) missing = Schema;
        else if (MatchesSchema(actual, Schema)) missing = [];
        else if (MatchesSchema(actual, HttpSchema)) { missing = ServerSchema; legacy = true; }
        else throw new InvalidOperationException("Incompatible logging schema.");

        // Only legacy eligibility needs the full index/table consistency scan.
        // Use this transaction's snapshot, including after any journal switch.
        using (var command = Command(legacy ? "PRAGMA integrity_check;" : "PRAGMA quick_check;", transaction))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read() || !string.Equals(reader.GetString(0), "ok", StringComparison.Ordinal) || reader.Read())
                throw new InvalidOperationException("Logging store integrity unavailable.");
        }
        ValidateForeignKeys(transaction);
        return missing;
    }

    private static bool MatchesSchema(List<(string Type, string Name, string Table, string? Sql)> actual,
        (string Type, string Name, string Table, string? Sql)[] expectedSchema)
    {
        // Exact owned DDL validates columns, PK/FK, CHECK and UNIQUE constraints,
        // and index definitions together, rather than merely finding table names.
        // Fold only SQLite-equivalent ASCII case/whitespace; quoted text,
        // non-ASCII identifiers, extra objects, defaults and constraints are exact.
        return actual.Count == expectedSchema.Length && expectedSchema.All(expected => actual.Any(row =>
            row.Type == expected.Type && row.Name == expected.Name && row.Table == expected.Table &&
            Normalize(row.Sql) == Normalize(expected.Sql)));
    }

    private void ValidateForeignKeys(SqliteTransaction transaction)
    {
        using var command = Command("PRAGMA foreign_key_check;", transaction);
        using var reader = command.ExecuteReader();
        if (reader.Read()) throw new InvalidOperationException("Logging foreign key integrity unavailable.");
    }

    private static string? Normalize(string? sql)
    {
        if (sql is null) return null;
        var result = new StringBuilder();
        char quoteEnd = '\0';
        bool space = false;
        foreach (var character in sql)
        {
            if (quoteEnd != '\0')
            {
                result.Append(character);
                if (character == quoteEnd) quoteEnd = '\0';
                continue;
            }
            // SQLite's CC_SPACE token starts with these five bytes. Its
            // continuation also accepts VT, which cannot start the token.
            if (character is ' ' or '\t' or '\n' or '\r' or '\f' || space && character == '\v')
            { space = true; continue; }
            if (space && result.Length > 0) result.Append(' ');
            space = false;
            quoteEnd = character switch
            {
                '\'' or '"' or '`' => character,
                '[' => ']',
                _ => '\0'
            };
            // Doubled quote delimiters close and immediately reopen without
            // transforming either delimiter or any of the quoted contents.
            result.Append(character is >= 'a' and <= 'z' ? (char)(character - ('a' - 'A')) : character);
        }
        var normalized = result.ToString();
        return quoteEnd == '\0' ? normalized.TrimEnd(';') : normalized;
    }

    internal void Insert(HttpLogEnvelope envelope)
    {
        using var transaction = connection.BeginTransaction();
        using var request = Command("""
            INSERT INTO HttpRequests
            (RequestId,StartedUtc,FinishedUtc,Method,Path,QueryString,AuthenticationState,AccountId,
             ObservedStatusCode,Outcome,TotalElapsedMs,ResponseStartElapsedMs,ResponseCompletionElapsedMs)
            VALUES ($request,$started,$finished,$method,$path,$query,$auth,$account,$status,$outcome,$total,$start,$completion);
            SELECT last_insert_rowid();
            """, transaction);
        Add(request, "$request", envelope.RequestId); Add(request, "$started", Utc(envelope.StartedUtc));
        Add(request, "$finished", Utc(envelope.FinishedUtc)); Add(request, "$method", envelope.Method);
        Add(request, "$path", envelope.Path); Add(request, "$query", envelope.QueryString);
        Add(request, "$auth", envelope.AuthenticationState); Add(request, "$account", envelope.AccountId);
        Add(request, "$status", envelope.ObservedStatusCode); Add(request, "$outcome", envelope.Outcome);
        Add(request, "$total", envelope.TotalElapsedMs); Add(request, "$start", envelope.ResponseStartElapsedMs);
        Add(request, "$completion", envelope.ResponseCompletionElapsedMs);
        var id = (long)request.ExecuteScalar()!;
        foreach (var error in envelope.Exceptions)
        {
            using var exception = Command("""
                INSERT INTO HttpExceptions
                (HttpRequestId,OccurredUtc,Ordinal,ExceptionType,Message,ExceptionText)
                VALUES ($request,$occurred,$ordinal,$type,$message,$text);
                """, transaction);
            Add(exception, "$request", id); Add(exception, "$occurred", Utc(error.OccurredUtc));
            Add(exception, "$ordinal", error.Ordinal); Add(exception, "$type", error.ExceptionType);
            Add(exception, "$message", error.Message); Add(exception, "$text", error.ExceptionText);
            exception.ExecuteNonQuery();
        }
        transaction.Commit(); // Disposal rolls back any uncommitted partial envelope.
    }

    internal void Insert(ServerExceptionEvent error)
    {
        using var command = Command("""
            INSERT INTO ServerExceptions
            (OccurredUtc,Category,LogLevel,EventId,EventName,LogMessage,ExceptionType,ExceptionMessage,ExceptionText,RequestId)
            VALUES ($occurred,$category,$level,$event,$name,$log,$type,$message,$text,$request);
            """);
        Add(command, "$occurred", Utc(error.OccurredUtc)); Add(command, "$category", error.Category);
        Add(command, "$level", error.Severity.ToString()); Add(command, "$event", error.EventId);
        Add(command, "$name", error.EventName); Add(command, "$log", error.LogMessage);
        Add(command, "$type", error.ExceptionType); Add(command, "$message", error.ExceptionMessage);
        Add(command, "$text", error.ExceptionText); Add(command, "$request", error.RequestId);
        command.ExecuteNonQuery();
    }

    private static string Utc(DateTime value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
    private static void Add(SqliteCommand command, string name, object? value) => command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    private SqliteCommand Command(string sql, SqliteTransaction? transaction = null) => new(sql, connection, transaction) { CommandTimeout = 1 };
    private void Execute(string sql, SqliteTransaction? transaction = null) { using var command = Command(sql, transaction); command.ExecuteNonQuery(); }
    private object? Scalar(string sql) { using var command = Command(sql); return command.ExecuteScalar(); }
    public void Dispose() => connection.Dispose();
}
