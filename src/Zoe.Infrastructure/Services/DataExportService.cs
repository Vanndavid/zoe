using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Zoe.Application.Interfaces;
using Zoe.Infrastructure.Persistence;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Exports every table to one JSON file and imports it back into an empty database. Tables are read
/// straight from SQLite, so new tables are included without changes here.
/// </summary>
public sealed class DataExportService : IDataExportService
{
    public const string FormatName = "zoe-export";
    public const string EncryptedExtension = ".zoe-export";
    public const int Pbkdf2Iterations = 600_000;

    private const string MigrationsTable = "__EFMigrationsHistory";
    private const string Base64Key = "$base64";
    private const byte EncryptedFormatVersion = 1;
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;

    private static readonly byte[] Magic = "ZOEX"u8.ToArray();
    private static readonly int HeaderSize = Magic.Length + 1 + SaltSize + NonceSize;

    // Filled in by Zoe itself (seeded rules, the settings row), so they don't make a database "used".
    // An import replaces their contents.
    private static readonly HashSet<string> SetupTables = new(StringComparer.Ordinal)
    {
        "PrivacyRules",
        "ClassificationRules",
        "UserSettings"
    };

    private readonly ZoeDbContext _dbContext;
    private readonly TimeProvider _clock;
    private readonly IActivityClassifier? _classifier;

    public DataExportService(
        ZoeDbContext dbContext,
        TimeProvider? clock = null,
        IActivityClassifier? classifier = null)
    {
        _dbContext = dbContext;
        _clock = clock ?? TimeProvider.System;
        _classifier = classifier;
    }

    public Task ExportEventsAsync(string filePath, CancellationToken cancellationToken = default) =>
        ExportAsync(filePath, password: null, cancellationToken);

    public async Task ExportAsync(string filePath, string? password, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var schemaVersion = (await _dbContext.Database.GetAppliedMigrationsAsync(cancellationToken)).LastOrDefault()
            ?? throw new InvalidOperationException("The database has no migrations applied yet.");

        var tables = new JsonObject();
        await WithConnectionAsync(async connection =>
        {
            foreach (var table in await GetTablesAsync(connection, cancellationToken))
            {
                tables[table] = await ReadTableAsync(connection, table, cancellationToken);
            }
        });

        var document = new JsonObject
        {
            ["format"] = FormatName,
            ["schemaVersion"] = schemaVersion,
            ["exportedAt"] = _clock.GetUtcNow().ToString("O"),
            ["tables"] = tables
        };

        var json = Encoding.UTF8.GetBytes(document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        var contents = string.IsNullOrEmpty(password) ? json : Encrypt(json, password);
        await File.WriteAllBytesAsync(filePath, contents, cancellationToken);
    }

    public async Task ImportAsync(string filePath, string? password, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var contents = await File.ReadAllBytesAsync(filePath, cancellationToken);
        var json = IsEncrypted(contents)
            ? Decrypt(contents, password ?? throw new InvalidOperationException("This export is encrypted. Enter its password."))
            : contents;

        JsonObject document;
        try
        {
            document = JsonNode.Parse(json)?.AsObject() ?? throw new InvalidDataException();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or InvalidDataException)
        {
            throw new InvalidDataException("This isn't a Zoe export.", ex);
        }

        if (document["format"]?.GetValue<string>() != FormatName ||
            document["schemaVersion"]?.GetValue<string>() is not { } schemaVersion ||
            document["tables"] is not JsonObject tables)
        {
            throw new InvalidDataException("This isn't a Zoe export.");
        }

        if (!_dbContext.Database.GetMigrations().Contains(schemaVersion))
        {
            throw new InvalidOperationException(
                "This export comes from a newer version of Zoe. Update Zoe, then import it again.");
        }

        if (!await IsDatabaseEmptyAsync(cancellationToken))
        {
            throw new InvalidOperationException(
                "Zoe already has data. Import only works into an empty database.");
        }

        // Rows go in under the schema they were exported with; later migrations then update them.
        await _dbContext.GetService<IMigrator>().MigrateAsync(schemaVersion, cancellationToken);

        await WithConnectionAsync(async connection =>
        {
            var existing = (await GetTablesAsync(connection, cancellationToken)).ToHashSet(StringComparer.Ordinal);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

            foreach (var (table, rows) in tables)
            {
                if (!existing.Contains(table))
                {
                    throw new InvalidDataException($"The export has a table this schema doesn't: {table}.");
                }

                await ExecuteAsync(connection, transaction, $"DELETE FROM {Quote(table)};", cancellationToken);
                foreach (var row in rows?.AsArray() ?? [])
                {
                    await InsertRowAsync(connection, transaction, table, row!.AsObject(), cancellationToken);
                }
            }

            await transaction.CommitAsync(cancellationToken);
        });

        await _dbContext.Database.MigrateAsync(cancellationToken);
        _classifier?.Invalidate();
    }

    public async Task<bool> IsDatabaseEmptyAsync(CancellationToken cancellationToken = default)
    {
        var empty = true;
        await WithConnectionAsync(async connection =>
        {
            foreach (var table in await GetTablesAsync(connection, cancellationToken))
            {
                if (SetupTables.Contains(table))
                {
                    continue;
                }

                await using var command = connection.CreateCommand();
                command.CommandText = $"SELECT EXISTS (SELECT 1 FROM {Quote(table)});";
                if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) != 0)
                {
                    empty = false;
                    return;
                }
            }
        });

        return empty;
    }

    public async Task DeleteAllDataAsync(CancellationToken cancellationToken = default)
    {
        await _dbContext.Database.EnsureDeletedAsync(cancellationToken);
        await _dbContext.Database.MigrateAsync(cancellationToken);
    }

    public static bool IsEncrypted(byte[] contents) =>
        contents.Length >= Magic.Length && contents.AsSpan(0, Magic.Length).SequenceEqual(Magic);

    /// <summary>
    /// Layout: "ZOEX", format version, salt, nonce (the header, also authenticated), tag, ciphertext.
    /// </summary>
    public static byte[] Encrypt(byte[] plaintext, string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);

        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var key = DeriveKey(password, salt);

        var output = new byte[HeaderSize + TagSize + plaintext.Length];
        Magic.CopyTo(output, 0);
        output[Magic.Length] = EncryptedFormatVersion;
        salt.CopyTo(output, Magic.Length + 1);
        nonce.CopyTo(output, Magic.Length + 1 + SaltSize);

        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(
            nonce,
            plaintext,
            output.AsSpan(HeaderSize + TagSize),
            output.AsSpan(HeaderSize, TagSize),
            output.AsSpan(0, HeaderSize));

        CryptographicOperations.ZeroMemory(key);
        return output;
    }

    public static byte[] Decrypt(byte[] contents, string password)
    {
        if (!IsEncrypted(contents) || contents.Length < HeaderSize + TagSize)
        {
            throw new InvalidDataException("This isn't an encrypted Zoe export.");
        }

        if (contents[Magic.Length] != EncryptedFormatVersion)
        {
            throw new InvalidDataException("This export was encrypted by a newer version of Zoe.");
        }

        var salt = contents.AsSpan(Magic.Length + 1, SaltSize).ToArray();
        var nonce = contents.AsSpan(Magic.Length + 1 + SaltSize, NonceSize);
        var key = DeriveKey(password, salt);
        var plaintext = new byte[contents.Length - HeaderSize - TagSize];

        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(
                nonce,
                contents.AsSpan(HeaderSize + TagSize),
                contents.AsSpan(HeaderSize, TagSize),
                plaintext,
                contents.AsSpan(0, HeaderSize));
            return plaintext;
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException("Wrong password, or the export is damaged.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] DeriveKey(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, KeySize);

    private async Task WithConnectionAsync(Func<DbConnection, Task> action)
    {
        var connection = _dbContext.Database.GetDbConnection();
        var opened = connection.State != System.Data.ConnectionState.Open;
        if (opened)
        {
            await connection.OpenAsync();
        }

        try
        {
            await action(connection);
        }
        finally
        {
            if (opened)
            {
                await connection.CloseAsync();
            }
        }
    }

    private static async Task<IReadOnlyList<string>> GetTablesAsync(DbConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";

        var tables = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var name = reader.GetString(0);
            if (name != MigrationsTable)
            {
                tables.Add(name);
            }
        }

        return tables;
    }

    private static async Task<JsonArray> ReadTableAsync(DbConnection connection, string table, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM {Quote(table)} ORDER BY rowid;";

        var rows = new JsonArray();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var row = new JsonObject();
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i) switch
                {
                    long value => JsonValue.Create(value),
                    double value => JsonValue.Create(value),
                    string value => JsonValue.Create(value),
                    byte[] value => new JsonObject { [Base64Key] = Convert.ToBase64String(value) },
                    var value => JsonValue.Create(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture))
                };
            }

            rows.Add(row);
        }

        return rows;
    }

    private static async Task InsertRowAsync(
        DbConnection connection,
        DbTransaction transaction,
        string table,
        JsonObject row,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;

        var columns = new List<string>();
        var parameters = new List<string>();
        foreach (var (column, value) in row)
        {
            var name = $"$p{columns.Count}";
            columns.Add(Quote(column));
            parameters.Add(name);

            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = ToDbValue(value);
            command.Parameters.Add(parameter);
        }

        command.CommandText =
            $"INSERT INTO {Quote(table)} ({string.Join(", ", columns)}) VALUES ({string.Join(", ", parameters)});";
        await command.ExecuteNonQueryAsync(ct);
    }

    private static object ToDbValue(JsonNode? value)
    {
        switch (value)
        {
            case null:
                return DBNull.Value;
            case JsonObject blob when blob[Base64Key] is JsonValue encoded:
                return Convert.FromBase64String(encoded.GetValue<string>());
            case JsonValue scalar:
                var element = scalar.GetValue<JsonElement>();
                return element.ValueKind switch
                {
                    JsonValueKind.String => element.GetString()!,
                    JsonValueKind.Number when element.TryGetInt64(out var integer) => integer,
                    JsonValueKind.Number => element.GetDouble(),
                    JsonValueKind.True => 1L,
                    JsonValueKind.False => 0L,
                    _ => DBNull.Value
                };
            default:
                throw new InvalidDataException("The export has a value Zoe can't read.");
        }
    }

    private static async Task ExecuteAsync(DbConnection connection, DbTransaction transaction, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }

    private static string Quote(string identifier) => $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
}
