using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Shape.Core;

namespace Shape.Upload;

/// <summary>
/// Private attachments: files linked to a row of an ordinary table, readable only
/// through Shape so the table's row scopes and roles decide who sees them (a user
/// who cannot read the case cannot read its documents). Mirror of the PHP
/// <c>Shape\Upload\AttachmentService</c>.
///
/// Every database step goes through <see cref="BatchExecutor"/>, so scopes, tenancy,
/// access roles, validators and the audit log apply exactly as for a normal mutation.
///
/// Routes (wired by <see cref="ShapeRouter"/>):
/// <c>POST /upload/&lt;name&gt;</c> (multipart: file + declared fields),
/// <c>GET /files/&lt;name&gt;/&lt;id&gt;</c> (stream), <c>DELETE /files/&lt;name&gt;/&lt;id&gt;</c>.
/// </summary>
public sealed class AttachmentService
{
    private static readonly Regex Ident = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    private readonly UploadManager _uploads;
    private readonly BatchExecutor _executor;

    public AttachmentService(UploadManager uploads, BatchExecutor executor)
    {
        _uploads = uploads;
        _executor = executor;
    }

    /// <summary>An opened attachment ready to be streamed. The caller disposes <see cref="Stream"/>.</summary>
    public sealed record AttachmentFile(Stream Stream, string Filename, string MimeType, long Size, string Sha256);

    /// <summary>Whether the upload entry stores private attachments.</summary>
    public bool IsAttachmentEntry(string name) => _uploads.Entry(name)?.Attachments != null;

    public async Task<Dictionary<string, object?>> UploadAsync(
        string name,
        IFormFileCollection files,
        IReadOnlyDictionary<string, string> form,
        Dictionary<string, object?> authContext)
    {
        var cfg = Config(name);
        _uploads.Authorize(name, authContext);

        var data = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in cfg.Fields)
        {
            if (!form.TryGetValue(field, out var v)) continue;
            data[field] = long.TryParse(v, out var n) && v.All(char.IsDigit) ? n : v;
        }

        var parents = AssertParents(cfg, data, authContext);
        AssertAccess("write", cfg, parents, authContext);
        return await Persist(name, cfg, data, () => _uploads.HandleAsync(name, files, authContext), authContext, parents);
    }

    /// <summary>
    /// Store generated content (a rendered PDF) as an attachment of the given upload entry, with the same
    /// authorisation as an upload: role gate, parent visibility, row scopes, validators and audit.
    /// </summary>
    public async Task<Dictionary<string, object?>> StoreGeneratedAsync(
        string name,
        byte[] bytes,
        string filename,
        IReadOnlyDictionary<string, object?> fields,
        Dictionary<string, object?> authContext)
    {
        var cfg = Config(name);
        _uploads.Authorize(name, authContext);
        var data = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in cfg.Fields)
            if (fields.TryGetValue(field, out var v)) data[field] = v;
        var parents = AssertParents(cfg, data, authContext);
        AssertAccess("write", cfg, parents, authContext);
        return await Persist(name, cfg, data,
            () => Task.FromResult(_uploads.StoreBytes(name, bytes, filename, authContext)), authContext, parents);
    }

    private Dictionary<string, Dictionary<string, object?>> AssertParents(Resolved cfg, Dictionary<string, object?> data, Dictionary<string, object?> authContext)
    {
        // Authorise the parent BEFORE storing anything.
        var rows = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var (field, table) in cfg.Parents)
        {
            if (!data.TryGetValue(field, out var parentId) || parentId is null)
            {
                throw new ApiException(
                    "UPLOAD_VALIDATION_ERROR",
                    $"Form field '{field}' is required.",
                    400,
                    null,
                    new Dictionary<string, object?>
                    {
                        ["expected"] = new Dictionary<string, object?> { ["form"] = field },
                        ["hint"] = $"Send '{field}' next to the file in the multipart body."
                    });
            }
            rows[field] = AssertParentVisible(table, parentId, authContext);
        }
        return rows;
    }

    private Dictionary<string, Dictionary<string, object?>> ParentsOfRow(Resolved cfg, Dictionary<string, object?> row, Dictionary<string, object?> authContext)
    {
        var rows = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var (field, table) in cfg.Parents)
        {
            var parent = row.TryGetValue(field, out var id) && id != null ? GetOne(table, id, authContext) : null;
            rows[field] = parent ?? throw new ApiException("NOT_FOUND", "Attachment not found.", 404);   // parent not visible: same as missing
        }
        return rows;
    }

    private static void AssertAccess(string action, Resolved cfg, Dictionary<string, Dictionary<string, object?>> parents, Dictionary<string, object?> authContext, Dictionary<string, object?>? attachment = null)
    {
        if (cfg.Access == null || cfg.Access(action, parents, authContext, attachment)) return;
        if (action == "read") throw new ApiException("NOT_FOUND", "Attachment not found.", 404);
        throw new ApiException("AUTH_FORBIDDEN", action == "write" ? "You are not allowed to add attachments here." : "You are not allowed to delete this attachment.", 403);
    }

    private async Task<Dictionary<string, object?>> Persist(
        string name,
        Resolved cfg,
        Dictionary<string, object?> data,
        Func<Task<Dictionary<string, object?>>> store,
        Dictionary<string, object?> authContext,
        Dictionary<string, Dictionary<string, object?>>? parents = null)
    {
        var stored = await store();
        var storage = _uploads.StorageFor(name);
        var key = (string)stored["id"]!;

        var c = cfg.Columns;
        var row = new Dictionary<string, object?>(data, StringComparer.Ordinal)
        {
            [c["file_key"]] = key,
            [c["filename"]] = CleanFilename((string)stored["filename"]!),
            [c["mime_type"]] = stored["mime_type"],
            [c["size_bytes"]] = stored["size"],
            [c["sha256"]] = stored["sha256"]
        };
        foreach (var (col, v) in cfg.Defaults)
            if (!row.ContainsKey(col))
                row[col] = v is Func<Dictionary<string, object?>, Dictionary<string, Dictionary<string, object?>>, object?> f ? f(authContext, parents ?? new()) : v;

        Dictionary<string, object?> res;
        try
        {
            var outcome = _executor.ExecuteMutations(
                new List<Dictionary<string, object?>>
                {
                    new() { ["ref"] = "attachment", ["table"] = cfg.Table, ["action"] = "insert", ["data"] = row }
                },
                authContext,
                useTransaction: true);
            res = ((List<Dictionary<string, object?>>)outcome["results"]!)[0];
        }
        catch
        {
            storage.Delete(key); // no orphan file when the row is refused
            throw;
        }

        var response = new Dictionary<string, object?>
        {
            ["id"] = res.TryGetValue("id", out var id) ? id : null,
            ["filename"] = row[c["filename"]],
            ["size"] = stored["size"],
            ["mime_type"] = stored["mime_type"],
            ["sha256"] = stored["sha256"]
        };
        foreach (var field in cfg.Fields)
            if (data.TryGetValue(field, out var fv)) response[field] = fv;
        Fire(cfg.OnAttached, name, response, parents ?? new(), authContext);
        return response;
    }

    /// <summary>
    /// Resolve an attachment for download. A row the caller may not see is reported as 404,
    /// the same as a missing one (no existence oracle).
    /// </summary>
    public AttachmentFile Open(string name, object id, Dictionary<string, object?> authContext)
    {
        var cfg = Config(name);
        _uploads.Authorize(name, authContext);
        var row = FindRow(cfg.Table, id, authContext);
        AssertAccess("read", cfg, ParentsOfRow(cfg, row, authContext), authContext, row);
        var c = cfg.Columns;
        var fileKey = Convert.ToString(row.GetValueOrDefault(c["file_key"])) ?? "";
        var stream = (fileKey.Length == 0 ? null : _uploads.StorageFor(name).Open(fileKey))   // no key: row without content (e.g. imported metadata only)
            ?? throw new ApiException("NOT_FOUND", "The attachment file is missing from storage.", 404);
        return new AttachmentFile(
            stream,
            Convert.ToString(row[c["filename"]])!,
            Convert.ToString(row.GetValueOrDefault(c["mime_type"])) ?? "application/octet-stream",
            Convert.ToInt64(row[c["size_bytes"]]),
            Convert.ToString(row.GetValueOrDefault(c["sha256"])) ?? "");
    }

    /// <summary>Delete the row (scopes, roles and audit apply), then the file.</summary>
    public void Delete(string name, object id, Dictionary<string, object?> authContext)
    {
        var cfg = Config(name);
        _uploads.Authorize(name, authContext);
        var row = FindRow(cfg.Table, id, authContext);
        var parents = ParentsOfRow(cfg, row, authContext);
        AssertAccess("delete", cfg, parents, authContext, row);
        var outcome = _executor.ExecuteMutations(
            new List<Dictionary<string, object?>>
            {
                new()
                {
                    ["ref"] = "attachment", ["table"] = cfg.Table, ["action"] = "delete",
                    ["filter"] = new Dictionary<string, object?> { ["id"] = row["id"] }
                }
            },
            authContext,
            useTransaction: true);
        var res = ((List<Dictionary<string, object?>>)outcome["results"]!)[0];
        if (Convert.ToInt32(res["affected"]) > 0)
        {
            var c = cfg.Columns;
            var oldKey = Convert.ToString(row.GetValueOrDefault(c["file_key"])) ?? "";
            if (oldKey.Length > 0) _uploads.StorageFor(name).Delete(oldKey);
            var desc = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = row["id"], ["filename"] = Convert.ToString(row[c["filename"]]), ["size"] = Convert.ToInt64(row[c["size_bytes"]]),
                ["mime_type"] = Convert.ToString(row.GetValueOrDefault(c["mime_type"])), ["sha256"] = Convert.ToString(row.GetValueOrDefault(c["sha256"]))
            };
            foreach (var f in cfg.Fields) if (row.TryGetValue(f, out var fv)) desc[f] = fv;
            Fire(cfg.OnDeleted, name, desc, parents, authContext);
        }
    }

    private static void Fire(Action<AttachmentEvent>? hook, string name, Dictionary<string, object?> attachment,
        Dictionary<string, Dictionary<string, object?>> parents, Dictionary<string, object?> authContext)
    {
        if (hook == null) return;
        try { hook(new AttachmentEvent(name, attachment, parents, authContext)); }
        catch (Exception e) { Console.Error.WriteLine($"attachments '{name}' hook failed: {e.Message}"); }   // the file operation already succeeded
    }

    // ── Internals ─────────────────────────────────────────────────────

    private sealed record Resolved(string Table, List<string> Fields, Dictionary<string, string> Parents,
        Func<string, Dictionary<string, Dictionary<string, object?>>, Dictionary<string, object?>, Dictionary<string, object?>?, bool>? Access,
        Action<AttachmentEvent>? OnAttached, Action<AttachmentEvent>? OnDeleted,
        Dictionary<string, string> Columns, Dictionary<string, object?> Defaults);

    private static readonly string[] LogicalColumns = { "file_key", "filename", "mime_type", "size_bytes", "sha256" };

    private Resolved Config(string name)
    {
        var att = _uploads.Entry(name)?.Attachments
            ?? throw new ApiException(
                "NOT_FOUND",
                $"Upload endpoint '{name}' does not store attachments.",
                404,
                null,
                new Dictionary<string, object?>
                {
                    ["hint"] = $"Declare Uploads[\"{name}\"].Attachments = new AttachmentsConfig {{ Table = ..., Fields = ... }}."
                });
        if (string.IsNullOrEmpty(att.Table) || !Ident.IsMatch(att.Table))
            throw new ApiException("UPLOAD_CONFIG_ERROR", $"Attachments of '{name}' need a valid 'Table'.", 500);

        var columns = LogicalColumns.ToDictionary(c => c, c => att.Columns.TryGetValue(c, out var m) ? m : c, StringComparer.Ordinal);
        foreach (var col in columns.Values)
            if (!Ident.IsMatch(col))
                throw new ApiException("UPLOAD_CONFIG_ERROR", $"Attachments of '{name}': invalid column name '{col}'.", 500);
        var fields = new List<string>(att.Fields);
        foreach (var field in att.Parents.Keys)
            if (!fields.Contains(field)) fields.Add(field);
        return new Resolved(att.Table, fields, new Dictionary<string, string>(att.Parents), att.Access, att.OnAttached, att.OnDeleted, columns, new Dictionary<string, object?>(att.Defaults));
    }

    /// <summary>Read one attachment row through the table's scoped <c>.get</c> mask.</summary>
    private Dictionary<string, object?> FindRow(string table, object id, Dictionary<string, object?> authContext) =>
        GetOne(table, id, authContext) ?? throw new ApiException("NOT_FOUND", "Attachment not found.", 404);

    private Dictionary<string, object?> AssertParentVisible(string table, object id, Dictionary<string, object?> authContext) =>
        GetOne(table, id, authContext) ?? throw new ApiException(
            "NOT_FOUND",
            $"The referenced {table} row was not found.",
            404,
            null,
            new Dictionary<string, object?> { ["hint"] = "Either it does not exist or you are not allowed to see it." });

    private Dictionary<string, object?>? GetOne(string table, object id, Dictionary<string, object?> authContext)
    {
        var outcome = _executor.Execute(
            new List<Dictionary<string, object?>>
            {
                new()
                {
                    ["ref"] = "one",
                    ["sql"] = table + ".get",
                    ["params"] = new Dictionary<string, object?> { ["id"] = id }
                }
            },
            authContext);
        var first = ((List<Dictionary<string, object?>>)outcome["results"]!)[0];
        var meta = (Dictionary<string, object?>)first["meta"]!;
        var cols = (List<string>)meta["columns"]!;
        var rows = (List<object?[]>)first["rows"]!;
        if (rows.Count == 0) return null;
        var row = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var i = 0; i < cols.Count; i++) row[cols[i]] = rows[0][i];
        return row;
    }

    /// <summary>Keep a readable name but strip path parts, quotes and control characters.</summary>
    internal static string CleanFilename(string name)
    {
        name = name.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        name = Regex.Replace(name, "[\\x00-\\x1F\\x7F\"]+", "").Trim();
        if (name.Length == 0 || name is "." or "..") return "file";
        return name.Length > 200 ? name[..200] : name;
    }
}
