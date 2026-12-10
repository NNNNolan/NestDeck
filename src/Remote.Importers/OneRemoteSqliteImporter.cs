using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Remote.Core.Importing;

namespace Remote.Importers;

internal static class OneRemoteSqliteImporter
{
    private static readonly byte[] SqliteHeader = "SQLite format 3\0"u8.ToArray();
    private static readonly string[] SidecarSuffixes = ["-wal", "-shm", "-journal"];
    private const int MinimumDatabaseBytes = 512;
    private const string DatabaseLockedCode = "one-remote-database-locked";
    private const string DatabaseSidecarCode = "one-remote-database-sidecar";
    private const string DatabaseNotPlainCode = "one-remote-database-not-plain";
    private const string DatabaseCorruptCode = "one-remote-database-corrupt";
    private const string DatabaseSchemaCode = "one-remote-database-schema";
    private const string DatabaseLegacySchemaCode = "one-remote-database-legacy-schema";
    private const string DatabaseChangedCode = "one-remote-database-changed";
    private const string DatabaseReadFailedCode = "one-remote-database-read-failed";
    private const string EncryptedSecretCode = "one-remote-database-secret-encrypted";

    private const string TableNamesSql = """
        SELECT name
        FROM pragma_table_list
        WHERE schema = 'main'
          AND type = 'table'
          AND lower(name) IN ('configs', 'servers', 'config', 'server')
        ORDER BY lower(name)
        LIMIT 4;
        """;

    private const string ConfigColumnsSql = """PRAGMA table_info("Configs");""";
    private const string ServerColumnsSql = """PRAGMA table_info("Servers");""";

    private const string ServersSql = """
        SELECT
            Id,
            Protocol,
            ClassVersion,
            CASE
                WHEN typeof(Json) = 'text' AND json_valid(Json) = 1
                THEN CASE
                    WHEN json_type(Json) = 'object'
                    THEN json_extract(Json, '$.Protocol')
                END
            END AS InnerProtocol,
            CASE
                WHEN typeof(Json) = 'text' AND json_valid(Json) = 1
                THEN CASE
                    WHEN json_type(Json) = 'object'
                    THEN json_extract(Json, '$.ClassVersion')
                END
            END AS InnerClassVersion,
            CASE
                WHEN typeof(Json) = 'text' AND json_valid(Json) = 1
                THEN CASE
                    WHEN json_type(Json) = 'object'
                    THEN json_object(
                        'Protocol', Protocol,
                        'ClassVersion', ClassVersion,
                        'DisplayName', json_extract(Json, '$.DisplayName'),
                        'Address', json_extract(Json, '$.Address'),
                        'Port', json_extract(Json, '$.Port'),
                        'UserName', json_extract(Json, '$.UserName'),
                        'TreeNodes', CASE
                            WHEN json_type(Json, '$.TreeNodes') = 'array'
                            THEN json(json_extract(Json, '$.TreeNodes'))
                        END,
                        'Tags', CASE
                            WHEN json_type(Json, '$.Tags') = 'array'
                            THEN json(json_extract(Json, '$.Tags'))
                        END,
                        'Note', json_extract(Json, '$.Note'),
                        'UsePrivateKeyForConnect', CASE
                            WHEN json_type(Json, '$.UsePrivateKeyForConnect') IS NULL THEN NULL
                            WHEN json_type(Json, '$.UsePrivateKeyForConnect') = 'null' THEN json('null')
                            WHEN json_type(Json, '$.UsePrivateKeyForConnect') = 'true' THEN json('true')
                            WHEN json_type(Json, '$.UsePrivateKeyForConnect') = 'false' THEN json('false')
                            ELSE json('{}')
                        END,
                        'AskPasswordWhenConnect', CASE
                            WHEN json_type(Json, '$.AskPasswordWhenConnect') IS NULL THEN NULL
                            WHEN json_type(Json, '$.AskPasswordWhenConnect') = 'null' THEN json('null')
                            WHEN json_type(Json, '$.AskPasswordWhenConnect') = 'true' THEN json('true')
                            WHEN json_type(Json, '$.AskPasswordWhenConnect') = 'false' THEN json('false')
                            ELSE json('{}')
                        END,
                        'OpenSftpOnConnected', CASE
                            WHEN json_type(Json, '$.OpenSftpOnConnected') IS NULL THEN NULL
                            WHEN json_type(Json, '$.OpenSftpOnConnected') = 'null' THEN json('null')
                            WHEN json_type(Json, '$.OpenSftpOnConnected') = 'true' THEN json('true')
                            WHEN json_type(Json, '$.OpenSftpOnConnected') = 'false' THEN json('false')
                            ELSE json('{}')
                        END,
                        'PrivateKeyPresent', CASE
                            WHEN COALESCE(
                                length(CAST(json_extract(Json, '$.PrivateKey') AS TEXT)),
                                0) > 0
                            THEN 'required'
                            ELSE ''
                        END,
                        'StartupPath', json_extract(Json, '$.StartupPath'),
                        'Domain', json_extract(Json, '$.Domain'),
                        'GatewayMode', json_extract(Json, '$.GatewayMode'),
                        'GatewayHostName', json_extract(Json, '$.GatewayHostName'),
                        'GatewayUserName', json_extract(Json, '$.GatewayUserName'),
                        'GatewayLogonMethod', json_extract(Json, '$.GatewayLogonMethod'),
                        'GatewayPort', json_extract(Json, '$.GatewayPort'),
                        'RdpWidth', json_extract(Json, '$.RdpWidth'),
                        'RdpHeight', json_extract(Json, '$.RdpHeight'),
                        'EnableClipboard', CASE
                            WHEN json_type(Json, '$.EnableClipboard') IS NULL THEN NULL
                            WHEN json_type(Json, '$.EnableClipboard') = 'null' THEN json('null')
                            WHEN json_type(Json, '$.EnableClipboard') = 'true' THEN json('true')
                            WHEN json_type(Json, '$.EnableClipboard') = 'false' THEN json('false')
                            ELSE json('{}')
                        END,
                        'Password', CASE
                            WHEN COALESCE(
                                length(CAST(json_extract(Json, '$.Password') AS TEXT)),
                                0) > 0
                            THEN 'required'
                            ELSE ''
                        END,
                        'GatewayPassword', CASE
                            WHEN COALESCE(
                                length(CAST(json_extract(Json, '$.GatewayPassword') AS TEXT)),
                                0) > 0
                            THEN 'required'
                            ELSE ''
                        END,
                        'InheritedCredentialName', CASE
                            WHEN COALESCE(
                                length(TRIM(CAST(
                                    json_extract(Json, '$.InheritedCredentialName') AS TEXT))),
                                0) > 0
                            THEN 'required'
                            ELSE ''
                        END,
                        'AlternateCredentials', CASE
                            WHEN json_type(Json, '$.AlternateCredentials') = 'array'
                                 AND COALESCE(
                                     json_array_length(Json, '$.AlternateCredentials'),
                                     0) > 0
                            THEN json('[null]')
                        END,
                        'CommandBeforeConnected', CASE
                            WHEN COALESCE(
                                length(CAST(
                                    json_extract(Json, '$.CommandBeforeConnected') AS TEXT)),
                                0) > 0
                            THEN 'required'
                            ELSE ''
                        END,
                        'CommandAfterDisconnected', CASE
                            WHEN COALESCE(
                                length(CAST(
                                    json_extract(Json, '$.CommandAfterDisconnected') AS TEXT)),
                                0) > 0
                            THEN 'required'
                            ELSE ''
                        END
                    )
                END
            END AS SafeJson
        FROM Servers
        ORDER BY Id
        LIMIT $limit;
        """;

    public static IReadOnlyList<ImportCandidate> Parse(
        ImportWorkspace workspace,
        string path)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var sourceName = Path
            .GetRelativePath(workspace.RootDirectory, path)
            .Replace('\\', '/');
        var sourceLocation = new ImportSourceLocation(sourceName);
        RejectSidecars(path, sourceLocation);

        FileStream file;
        long length;
        try
        {
            file = workspace.OpenRead(path, out length);
        }
        catch (ImportFormatException exception) when (exception.Code == "file-locked")
        {
            throw Locked(sourceLocation);
        }
        catch (ImportFormatException exception) when (exception.Code == "source-changed")
        {
            throw Changed(sourceLocation);
        }

        using (file)
        {
            ValidateHeader(file, length, sourceLocation);
            var hashBefore = ComputeHash(file);
            try
            {
                return ReadDatabase(
                    path,
                    sourceName,
                    workspace.Budget.Limits.MaxEntries,
                    workspace.Budget,
                    sourceLocation);
            }
            catch (SqliteException exception)
            {
                throw Translate(exception, sourceLocation);
            }
            catch (IOException)
            {
                throw Locked(sourceLocation);
            }
            finally
            {
                RejectSidecars(path, sourceLocation);
                var hashAfter = ComputeHash(file);
                if (!CryptographicOperations.FixedTimeEquals(hashBefore, hashAfter))
                {
                    throw Changed(sourceLocation);
                }
            }
        }
    }

    private static IReadOnlyList<ImportCandidate> ReadDatabase(
        string path,
        string sourceName,
        int maxEntries,
        ImportReadBudget budget,
        ImportSourceLocation sourceLocation)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString();

        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        ConfigureConnection(connection);
        using var transaction = connection.BeginTransaction(
            IsolationLevel.Serializable,
            deferred: true);
        try
        {
            ValidateSchema(connection, transaction, sourceLocation);
            var candidates = new List<ImportCandidate>();
            var rowIndex = 0;

            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = ServersSql;
                command.Parameters.AddWithValue("$limit", checked(maxEntries + 1));
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    if (candidates.Count >= maxEntries)
                    {
                        budget.MarkIncomplete("entry-limit", "导入条目数量超过限制");
                        break;
                    }

                    candidates.Add(ParseRow(reader, rowIndex++, sourceName));
                }
            }

            transaction.Commit();
            return candidates;
        }
        catch
        {
            try
            {
                transaction.Rollback();
            }
            catch (SqliteException)
            {
            }

            throw;
        }
    }

    private static void ConfigureConnection(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA trusted_schema = OFF;";
        command.ExecuteNonQuery();
    }

    private static void ValidateSchema(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ImportSourceLocation location)
    {
        var tableNames = ReadStrings(connection, transaction, TableNamesSql);
        var hasConfigs = tableNames.Contains("Configs", StringComparer.OrdinalIgnoreCase);
        var hasServers = tableNames.Contains("Servers", StringComparer.OrdinalIgnoreCase);
        if (!hasConfigs || !hasServers)
        {
            var legacy = tableNames.Contains("Config", StringComparer.OrdinalIgnoreCase) ||
                         tableNames.Contains("Server", StringComparer.OrdinalIgnoreCase);
            throw legacy
                ? new ImportFormatException(
                    DatabaseLegacySchemaCode,
                    "这是旧版 1Remote 数据库结构，请使用 1Remote 官方 JSON 导出",
                    location)
                : new ImportFormatException(
                    DatabaseSchemaCode,
                    "1Remote 数据库结构不受支持",
                    location);
        }

        var configColumns = ReadStrings(connection, transaction, ConfigColumnsSql, nameOrdinal: 1);
        if (!ColumnsEqual(configColumns, "Key", "Value"))
        {
            throw new ImportFormatException(
                DatabaseSchemaCode,
                "1Remote 配置表结构不受支持",
                location);
        }

        var serverColumns = ReadStrings(connection, transaction, ServerColumnsSql, nameOrdinal: 1);
        if (!ColumnsEqual(serverColumns, "Id", "Protocol", "ClassVersion", "Json"))
        {
            throw new ImportFormatException(
                DatabaseSchemaCode,
                "1Remote 主机表结构不受支持",
                location);
        }
    }

    private static ImportCandidate ParseRow(
        SqliteDataReader reader,
        int index,
        string sourceName)
    {
        var id = GetText(reader, 0);
        var location = LocationFor(sourceName, index, id);
        var stableKey = ImportSourceKey.TryCreate(ImportFormat.OneRemoteSqlite, id);
        if (stableKey is null)
        {
            return Blocked(
                location,
                null,
                "one-remote-id-invalid",
                "1Remote 记录标识无效，无法建立稳定来源绑定");
        }

        var protocol = GetText(reader, 1);
        var classVersion = GetText(reader, 2);
        if (protocol is null || classVersion is null)
        {
            return Blocked(
                location,
                stableKey,
                "one-remote-metadata-invalid",
                "1Remote 记录的类型信息不完整，未读取");
        }

        if (protocol is not ("SSH" or "RDP") ||
            !OneRemoteJsonImporter.IsSupported(protocol, classVersion))
        {
            return Blocked(
                location,
                stableKey,
                "unsupported-type",
                "不支持的 1Remote 类型");
        }

        if (!InnerMetadataMatches(reader, 3, protocol) ||
            !InnerMetadataMatches(reader, 4, classVersion))
        {
            return Blocked(
                location,
                stableKey,
                "one-remote-metadata-conflict",
                "1Remote 记录的表字段与 Json 协议或版本不一致");
        }

        if (reader.IsDBNull(5))
        {
            return Blocked(
                location,
                stableKey,
                "one-remote-json-invalid",
                "1Remote 记录的 Json 无效或不是对象，未读取");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(reader.GetString(5), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 64
            });
        }
        catch (JsonException)
        {
            return Blocked(
                location,
                stableKey,
                "one-remote-json-invalid",
                "1Remote 记录的 Json 无效或不是对象，未读取");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Blocked(
                    location,
                    stableKey,
                    "one-remote-json-invalid",
                    "1Remote 记录的 Json 无效或不是对象，未读取");
            }

            var candidate = OneRemoteJsonImporter.ParseRecord(
                root,
                location,
                protocol,
                classVersion,
                encryptedSecrets: true);
            candidate = candidate with
            {
                SourceFormat = ImportFormat.OneRemoteSqlite,
                StableSourceKey = stableKey
            };

            if (!OneRemoteJsonImporter.HasDatabaseSecretMarker(root))
            {
                return candidate;
            }

            var warning = ImportCandidateFactory.Warning(
                EncryptedSecretCode,
                "数据库中的凭据或密钥字段已加密，未读取值，需要在目标重新绑定",
                location);
            return candidate with
            {
                Credentials = candidate.Credentials | ImportCredentialPresence.Encrypted,
                Diagnostics = candidate.Diagnostics.Append(warning).ToArray()
            };
        }
    }

    private static ImportCandidate Blocked(
        ImportSourceLocation location,
        ImportSourceKey? stableKey,
        string code,
        string message)
    {
        return OneRemoteJsonImporter
            .Blocked(location, code, message) with
        {
            SourceFormat = ImportFormat.OneRemoteSqlite,
            StableSourceKey = stableKey
        };
    }

    private static ImportSourceLocation LocationFor(
        string sourceName,
        int index,
        string? id)
    {
        return new ImportSourceLocation(
            sourceName,
            null,
            ImportSourceKey.IsValidRecordId(id)
                ? id
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"[{index}]"));
    }

    private static bool InnerMetadataMatches(
        SqliteDataReader reader,
        int ordinal,
        string expected)
    {
        if (reader.IsDBNull(ordinal))
        {
            return true;
        }

        return reader.GetValue(ordinal) is string value &&
               (value.Length == 0 || string.Equals(value, expected, StringComparison.Ordinal));
    }

    private static string? GetText(SqliteDataReader reader, int ordinal)
    {
        return reader.IsDBNull(ordinal)
            ? null
            : reader.GetValue(ordinal) as string;
    }

    private static void ValidateHeader(
        FileStream file,
        long length,
        ImportSourceLocation location)
    {
        if (length < MinimumDatabaseBytes)
        {
            throw new ImportFormatException(
                DatabaseCorruptCode,
                "1Remote 数据库文件不完整",
                location);
        }

        Span<byte> header = stackalloc byte[20];
        file.Position = 0;
        file.ReadExactly(header);
        if (!header[..SqliteHeader.Length].SequenceEqual(SqliteHeader))
        {
            throw new ImportFormatException(
                DatabaseNotPlainCode,
                "文件不是可识别的明文 SQLite，可能已加密或损坏，请使用 1Remote 官方 JSON 导出",
                location);
        }

        if (header[18] != 1 || header[19] != 1)
        {
            throw new ImportFormatException(
                DatabaseSidecarCode,
                "1Remote 数据库处于 WAL 模式，未读取，请使用一致的非 WAL 备份或 1Remote 官方 JSON 导出",
                location);
        }
    }

    private static byte[] ComputeHash(FileStream file)
    {
        file.Position = 0;
        return SHA256.HashData(file);
    }

    private static void RejectSidecars(
        string path,
        ImportSourceLocation location)
    {
        foreach (var suffix in SidecarSuffixes)
        {
            if (File.Exists(path + suffix))
            {
                throw new ImportFormatException(
                    DatabaseSidecarCode,
                    "检测到 1Remote 数据库的 WAL、共享内存或回滚日志，请使用一致的非 WAL 备份或 1Remote 官方 JSON 导出",
                    location);
            }
        }
    }

    private static IReadOnlyList<string> ReadStrings(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        int nameOrdinal = 0)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
        {
            values.Add(reader.GetString(nameOrdinal));
        }

        return values;
    }

    private static bool ColumnsEqual(
        IReadOnlyList<string> actual,
        params string[] expected)
    {
        return actual.Count == expected.Length &&
               expected.All(column =>
                   actual.Contains(column, StringComparer.OrdinalIgnoreCase));
    }

    private static ImportFormatException Translate(
        SqliteException exception,
        ImportSourceLocation location)
    {
        return exception.SqliteErrorCode switch
        {
            5 or 6 => Locked(location),
            11 or 26 => new ImportFormatException(
                DatabaseCorruptCode,
                "1Remote 数据库已损坏或不是可读取的 SQLite 文件",
                location),
            14 => new ImportFormatException(
                DatabaseLockedCode,
                "无法打开 1Remote 数据库，请使用 1Remote 官方 JSON 导出",
                location),
            _ => new ImportFormatException(
                DatabaseReadFailedCode,
                "无法只读读取 1Remote 数据库，请使用 1Remote 官方 JSON 导出",
                location)
        };
    }

    private static ImportFormatException Locked(ImportSourceLocation location)
    {
        return new ImportFormatException(
            DatabaseLockedCode,
            "1Remote 数据库被占用，关闭 1Remote 后重试；WAL 数据库请使用一致的非 WAL 备份或 1Remote 官方 JSON 导出",
            location);
    }

    private static ImportFormatException Changed(ImportSourceLocation location)
    {
        return new ImportFormatException(
            DatabaseChangedCode,
            "导入期间 1Remote 数据库发生变化，请重新选择",
            location);
    }

}
