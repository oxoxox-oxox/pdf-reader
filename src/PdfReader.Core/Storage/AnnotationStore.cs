using System.Text.Json;
using Microsoft.Data.Sqlite;
using PdfReader.Core.Annotations;
using PdfReader.Core.Models;

namespace PdfReader.Core.Storage;

/// <summary>
/// Persists annotations and per-document reading state in SQLite (WAL mode).
/// </summary>
public sealed class AnnotationStore : IDisposable
{
    private readonly string _connectionString;
    private readonly object _lock = new();
    private SqliteConnection? _connection;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public string DatabasePath { get; }

    public AnnotationStore(string? dbPath = null)
    {
        DatabasePath = dbPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "PdfReader",
            "reader.db");

        var dir = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();

        InitializeSchema();
    }

    private SqliteConnection GetConnection()
    {
        if (_connection is { State: System.Data.ConnectionState.Open })
            return _connection;

        _connection = new SqliteConnection(_connectionString);
        _connection.Open();
        using var pragma = _connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;";
        pragma.ExecuteNonQuery();
        return _connection;
    }

    private void InitializeSchema()
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS documents (
                    doc_hash TEXT PRIMARY KEY,
                    last_path TEXT NOT NULL,
                    last_page INTEGER NOT NULL DEFAULT 0,
                    scroll_y REAL NOT NULL DEFAULT 0,
                    zoom REAL NOT NULL DEFAULT 1.0,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS annotations (
                    id TEXT PRIMARY KEY,
                    doc_hash TEXT NOT NULL,
                    page_index INTEGER NOT NULL,
                    type TEXT NOT NULL,
                    color TEXT NOT NULL,
                    stroke_width REAL NOT NULL DEFAULT 0,
                    payload_json TEXT NOT NULL,
                    text_content TEXT NOT NULL DEFAULT '',
                    created_at TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_annotations_doc_page
                    ON annotations(doc_hash, page_index);
                """;
            cmd.ExecuteNonQuery();
        }
    }

    public Dictionary<int, List<PageAnnotation>> LoadAnnotations(string docHash)
    {
        var result = new Dictionary<int, List<PageAnnotation>>();
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, page_index, type, color, stroke_width, payload_json, text_content, created_at
                FROM annotations
                WHERE doc_hash = $docHash
                ORDER BY created_at ASC;
                """;
            cmd.Parameters.AddWithValue("$docHash", docHash);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetString(0);
                var pageIndex = reader.GetInt32(1);
                var typeStr = reader.GetString(2);
                var color = reader.GetString(3);
                var strokeWidth = (float)reader.GetDouble(4);
                var payloadJson = reader.GetString(5);
                var textContent = reader.GetString(6);
                var createdAtStr = reader.GetString(7);
                var createdAt = DateTimeOffset.TryParse(createdAtStr, out var dt) ? dt : DateTimeOffset.UtcNow;

                PageAnnotation? annot = null;
                if (typeStr == "ink")
                {
                    var payload = JsonSerializer.Deserialize<InkPayload>(payloadJson, JsonOptions);
                    if (payload?.Points is { Count: > 0 })
                    {
                        annot = new InkAnnotation
                        {
                            Id = id,
                            PageIndex = pageIndex,
                            ColorHex = color,
                            StrokeWidthPt = strokeWidth,
                            Points = payload.Points,
                            CreatedAt = createdAt
                        };
                    }
                }
                else if (typeStr == "highlight")
                {
                    var payload = JsonSerializer.Deserialize<HighlightPayload>(payloadJson, JsonOptions);
                    if (payload?.Rects is { Count: > 0 })
                    {
                        annot = new HighlightAnnotation
                        {
                            Id = id,
                            PageIndex = pageIndex,
                            ColorHex = color,
                            Opacity = payload.Opacity > 0.05f ? payload.Opacity : 0.52f,
                            Rects = payload.Rects,
                            SelectedText = textContent,
                            CreatedAt = createdAt
                        };
                    }
                }

                if (annot != null)
                {
                    if (!result.TryGetValue(pageIndex, out var list))
                    {
                        list = [];
                        result[pageIndex] = list;
                    }
                    list.Add(annot);
                }
            }
        }
        return result;
    }

    public void SaveAnnotation(string docHash, PageAnnotation annotation)
    {
        string typeStr;
        double strokeWidth = 0;
        string payloadJson;
        var textContent = string.Empty;

        switch (annotation)
        {
            case InkAnnotation ink:
                typeStr = "ink";
                strokeWidth = ink.StrokeWidthPt;
                payloadJson = JsonSerializer.Serialize(new InkPayload(ink.Points), JsonOptions);
                break;
            case HighlightAnnotation hl:
                typeStr = "highlight";
                payloadJson = JsonSerializer.Serialize(new HighlightPayload(hl.Rects, hl.Opacity), JsonOptions);
                textContent = hl.SelectedText;
                break;
            default:
                throw new NotSupportedException($"Unsupported annotation type: {annotation.GetType().Name}");
        }

        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO annotations (id, doc_hash, page_index, type, color, stroke_width, payload_json, text_content, created_at)
                VALUES ($id, $docHash, $pageIndex, $type, $color, $strokeWidth, $payloadJson, $textContent, $createdAt)
                ON CONFLICT(id) DO UPDATE SET
                    color = excluded.color,
                    stroke_width = excluded.stroke_width,
                    payload_json = excluded.payload_json,
                    text_content = excluded.text_content;
                """;
            cmd.Parameters.AddWithValue("$id", annotation.Id);
            cmd.Parameters.AddWithValue("$docHash", docHash);
            cmd.Parameters.AddWithValue("$pageIndex", annotation.PageIndex);
            cmd.Parameters.AddWithValue("$type", typeStr);
            cmd.Parameters.AddWithValue("$color", annotation.ColorHex);
            cmd.Parameters.AddWithValue("$strokeWidth", strokeWidth);
            cmd.Parameters.AddWithValue("$payloadJson", payloadJson);
            cmd.Parameters.AddWithValue("$textContent", textContent);
            cmd.Parameters.AddWithValue("$createdAt", annotation.CreatedAt.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    public void DeleteAnnotation(string annotationId)
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM annotations WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", annotationId);
            cmd.ExecuteNonQuery();
        }
    }

    public void DeleteAnnotationsForDocument(string docHash)
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM annotations WHERE doc_hash = $docHash;";
            cmd.Parameters.AddWithValue("$docHash", docHash);
            cmd.ExecuteNonQuery();
        }
    }

    public void SaveReadingState(DocumentReadingState state)
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO documents (doc_hash, last_path, last_page, scroll_y, zoom, updated_at)
                VALUES ($docHash, $lastPath, $lastPage, $scrollY, $zoom, $updatedAt)
                ON CONFLICT(doc_hash) DO UPDATE SET
                    last_path = excluded.last_path,
                    last_page = excluded.last_page,
                    scroll_y = excluded.scroll_y,
                    zoom = excluded.zoom,
                    updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$docHash", state.DocumentHash);
            cmd.Parameters.AddWithValue("$lastPath", state.LastPath);
            cmd.Parameters.AddWithValue("$lastPage", state.LastPageIndex);
            cmd.Parameters.AddWithValue("$scrollY", state.ScrollY);
            cmd.Parameters.AddWithValue("$zoom", state.Zoom);
            cmd.Parameters.AddWithValue("$updatedAt", state.UpdatedAt.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    public DocumentReadingState? LoadReadingState(string docHash)
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT doc_hash, last_path, last_page, scroll_y, zoom, updated_at
                FROM documents
                WHERE doc_hash = $docHash;
                """;
            cmd.Parameters.AddWithValue("$docHash", docHash);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return null;

            return new DocumentReadingState(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetDouble(3),
                reader.GetDouble(4),
                DateTimeOffset.TryParse(reader.GetString(5), out var dt) ? dt : DateTimeOffset.UtcNow);
        }
    }

    private sealed record InkPayload(List<NormalizedPoint> Points);
    private sealed record HighlightPayload(List<NormalizedRect> Rects, float Opacity);

    public void Dispose()
    {
        lock (_lock)
        {
            _connection?.Dispose();
            _connection = null;
        }
    }
}
