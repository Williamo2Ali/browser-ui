using Microsoft.Data.Sqlite;

namespace BrowserUI.Services.Vault;

// The vault/container/crypto layers treat SQLite as opaque bytes. This is
// the single customization point (reference §8): the target application
// supplies its own CREATE text, migrations and required table names here.
// The reference itself defines no tables for any application.
public interface IVaultSchemaProvider
{
    int CurrentVersion { get; }               // stored in PRAGMA user_version
    string[] RequiredTables { get; }          // tables checked on import/open
    string CreateSchemaSql { get; }           // CREATE TABLE/INDEX text
    void Seed(SqliteConnection conn);         // optional founding rows
    void Migrate(SqliteConnection conn, int fromVersion); // caller owns the transaction
    void RefreshPublicCounts(SqliteConnection conn, VaultHeader header);
}
