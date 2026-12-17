using Microsoft.Data.Sqlite;
using Silksong_Rando_Logic_Manager.Data.Migrations;

namespace Silksong_Rando_Logic_Manager.Services;

internal static class MapCutoverSnapshotScrub
{
    // The caller supplies a disposable copy with no acquisition handles open.
    // Rebuild even if live activation already dropped the table: online backup
    // can copy residual free pages. The outgoing artifact is a single DB file.
    internal static async Task ScrubAsync(string path, CancellationToken token)
    {
        await using var copy = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        await copy.OpenAsync(token);
        await using var command = copy.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = DELETE";
        if (!string.Equals(await command.ExecuteScalarAsync(token) as string, "delete", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The disposable database could not be prepared as a single SQLite file.");
        command.CommandText = $"PRAGMA secure_delete = ON; DROP TABLE IF EXISTS \"{BakeAreaMap.IdentityTable}\"; VACUUM;";
        await command.ExecuteNonQueryAsync(token);
    }
}
