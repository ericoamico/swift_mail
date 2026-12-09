using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;

namespace SwiftMail.Infrastructure.Persistence;

/// <summary>Opens connections to the local SQLite database and applies schema migrations.</summary>
public sealed class SqliteDatabase
{
    private readonly string _connectionString;
    private readonly string _path;
    private static int _handlersRegistered;

    public SqliteDatabase(AppPaths paths) : this(paths.DatabasePath) { }

    public SqliteDatabase(string databasePath)
    {
        _path = databasePath;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            ForeignKeys = true,
            DefaultTimeout = 30,
            Pooling = true,
        }.ToString();
        RegisterTypeHandlers();
    }

    public string DatabasePath => _path;

    public static void RegisterTypeHandlers()
    {
        if (Interlocked.Exchange(ref _handlersRegistered, 1) == 1) return;
        SqlMapper.RemoveTypeMap(typeof(DateTimeOffset));
        SqlMapper.RemoveTypeMap(typeof(DateTimeOffset?));
        SqlMapper.AddTypeHandler(new DateTimeOffsetHandler());
    }

    public async Task<SqliteConnection> OpenAsync(CancellationToken ct = default)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    /// <summary>Creates the database if needed and brings the schema to the latest version.</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(_path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await connection.ExecuteAsync("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;").ConfigureAwait(false);
        var current = await connection.ExecuteScalarAsync<long>("PRAGMA user_version;").ConfigureAwait(false);
        if (current > Migrations.LatestVersion)
            throw new InvalidOperationException(
                $"O banco de dados foi criado por uma versão mais nova do SwiftMail (esquema {current}; esta versão conhece até {Migrations.LatestVersion}). Atualize o SwiftMail.");
        if (current > 0 && current < Migrations.LatestVersion)
            LastMigrationBackup = BackupBeforeMigration(connection, current);
        Migrations.Apply(connection);
    }

    /// <summary>Path of the copy taken before the last schema upgrade, if one was needed.</summary>
    public string? LastMigrationBackup { get; private set; }

    private const int MigrationBackupsToKeep = 3;

    internal string BackupBeforeMigration(SqliteConnection connection, long fromVersion)
    {
        var dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_path))!, "backups");
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, $"pre-migracao-v{fromVersion}-{DateTime.UtcNow:yyyyMMddHHmmss}.db");
        using (var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = target, Pooling = false }.ToString()))
        {
            dest.Open();
            connection.BackupDatabase(dest);
        }
        foreach (var old in Directory.GetFiles(dir, "pre-migracao-v*.db").OrderByDescending(File.GetCreationTimeUtc).ThenByDescending(f => f).Skip(MigrationBackupsToKeep))
        {
            try { File.Delete(old); } catch (IOException) { }
        }
        return target;
    }

    /// <summary>Consistent online backup using the SQLite backup API.</summary>
    public async Task BackupToAsync(string destinationPath, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationPath))!);
        await using var source = await OpenAsync(ct).ConfigureAwait(false);
        await using var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = destinationPath, Pooling = false }.ToString());
        await dest.OpenAsync(ct).ConfigureAwait(false);
        source.BackupDatabase(dest);
    }

    private sealed class DateTimeOffsetHandler : SqlMapper.TypeHandler<DateTimeOffset>
    {
        public override void SetValue(IDbDataParameter parameter, DateTimeOffset value)
        {
            parameter.DbType = DbType.Int64;
            parameter.Value = value.ToUnixTimeMilliseconds();
        }

        public override DateTimeOffset Parse(object value) => value switch
        {
            long l => DateTimeOffset.FromUnixTimeMilliseconds(l),
            int i => DateTimeOffset.FromUnixTimeMilliseconds(i),
            string s when long.TryParse(s, out var l2) => DateTimeOffset.FromUnixTimeMilliseconds(l2),
            string s => DateTimeOffset.Parse(s, System.Globalization.CultureInfo.InvariantCulture),
            _ => DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)),
        };
    }
}
